using System.IO;
using AlesteLink.Core;

namespace AlesteCommander.Core.Devices;

/// <summary>
/// A phone that is reached through the network by the app Aleste Link. The app knows files by their paths. The ids here stay the same when a file gets another name, as with a cable:
/// when a file is replaced, both versions change their names, and a path would lead to the wrong one.
/// </summary>
internal sealed class LinkConnection : IDeviceConnection
{
    private readonly Func<LinkClient> _open;
    private readonly string _name;
    private readonly CancellationToken _ct;
    private readonly Dictionary<string, string> _paths = [], _ids = new(StringComparer.Ordinal);
    private LinkClient _client;
    private int _last;

    public LinkConnection(Func<LinkClient> open, string name, CancellationToken ct)
    {
        (_open, _name, _ct) = (open, name, ct);
        _client = open();
    }

    /// <summary>With the number that Windows has for a lost connection, so that operations try again by themselves.</summary>
    internal static IOException Lost(string message, Exception inner)
    {
        const int lost = unchecked((int)0x80070040);
        return new LostConnectionException(message, inner, lost);
    }

    private sealed class LostConnectionException : IOException
    {
        public LostConnectionException(string message, Exception inner, int number) : base(message, inner) => HResult = number;
    }

    private T Call<T>(Func<LinkClient, T> action)
    {
        _ct.ThrowIfCancellationRequested();
        return Guard(() =>
        {
            if (!_client.IsUsable)
            {
                // Somebody has closed a file before its end.
                _client.Dispose();
                _client = _open();
            }
            return action(_client);
        });
    }

    /// <summary>Gives errors of the connection the same form as everywhere else.</summary>
    private T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch (LostException e)
        {
            _ct.ThrowIfCancellationRequested();
            throw Lost("The connection to the phone was lost.", e);
        }
        catch (InvalidDataException e) { throw new IOException(e.Message, e); }
    }

    /// <summary>Asks the phone each time, because this also tells whether it is still there.</summary>
    public string? Name => Call(c => { c.List(""); return _name; });
    public string? Serial => Call(c => c.Id);

    private string PathOf(string id) => _paths.GetValueOrDefault(id) ?? throw new FileNotFoundException("The file is not on the phone any more.");

    private string IdOf(string path)
    {
        if (_ids.TryGetValue(path, out string? id)) return id;
        _paths[id = (++_last).ToString()] = path;
        return _ids[path] = id;
    }

    private void Forget(string id)
    {
        if (_paths.Remove(id, out string? path)) _ids.Remove(path);
    }

    private DeviceEntry Known(Entry entry) => new(IdOf(entry.Path), entry.Name, entry.IsDirectory, entry.Size, entry.ModifiedUtc);

    public IEnumerable<DeviceEntry> List(string? directory) => Call(c => c.List(directory is null ? "" : PathOf(directory))).ConvertAll(Known);

    public DeviceEntry? Get(string id)
    {
        if (!_paths.TryGetValue(id, out string? path)) return null;
        Entry? entry = Call(c => c.Get(path));
        // The phone finds "a" for "A" as well. The name has to be the one that stands there.
        return entry is null ? null : new DeviceEntry(id, entry.Name, entry.IsDirectory, entry.Size, entry.ModifiedUtc);
    }

    public Stream Read(string file) => new Data(this, Call(c => c.OpenRead(PathOf(file))));

    public string Write(string directory, string name, long size, DateTime? modifiedUtc, Func<byte[], int> read) => Call(c =>
    {
        string path = PathOf(directory);
        c.Write(path, name, new Source(size, read), modifiedUtc);
        return IdOf($"{path}/{name}");
    });

    public string MakeDirectory(string directory, string name) => Call(c =>
    {
        string path = $"{PathOf(directory)}/{name}";
        c.MakeDirectory(path);
        return IdOf(path);
    });

    public void Rename(string id, string name)
    {
        string old = PathOf(id), path = $"{old[..old.LastIndexOf('/')]}/{name}";
        Call(c => { c.Rename(old, name); return true; });
        foreach (var (known, itsPath) in _paths.Where(p => p.Value == old || p.Value.StartsWith(old + "/", StringComparison.Ordinal)).ToList())
        {
            _ids.Remove(itsPath);
            _paths[known] = path + itsPath[old.Length..];
        }
        foreach (var (known, itsPath) in _paths.Where(p => p.Value == path || p.Value.StartsWith(path + "/", StringComparison.Ordinal))) _ids[itsPath] = known;
    }

    public void Delete(string id)
    {
        Call(c => { c.Delete(PathOf(id)); return true; });
        Forget(id);
    }

    public long? FreeSpace(string storage) => Call(c => c.FreeSpace(PathOf(storage)));

    public void Dispose() => _client.Dispose();

    /// <summary>While a file is read, the connection can do nothing else, so nothing is asked in between.</summary>
    private sealed class Data(LinkConnection owner, Stream data) : OneWay
    {
        public override bool CanRead => true;
        public override int Read(byte[] buffer, int offset, int count) => owner.Guard(() => data.Read(buffer, offset, count));

        protected override void Dispose(bool disposing)
        {
            if (disposing) data.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>What an operation reads piece by piece, with its own size of pieces.</summary>
    private sealed class Source(long size, Func<byte[], int> read) : OneWay
    {
        private byte[] _piece = [];

        public override bool CanRead => true;
        public override long Length => size;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_piece.Length != count) _piece = new byte[count];
            int got = read(_piece);
            Array.Copy(_piece, 0, buffer, offset, got);
            return got;
        }
    }

    private abstract class OneWay : Stream
    {
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
