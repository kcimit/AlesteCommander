using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AlesteLink.Core;

/// <summary>What the server needs from the phone. Calls come from several threads.</summary>
public interface ILinkHost
{
    string Name { get; }
    /// <summary>Stays the same as long as the app is installed.</summary>
    string Id { get; }
    /// <summary>Of the app, to see whether an update has worked.</summary>
    string Version { get; }
    FileStore Files { get; }
    bool IsTrusted(byte[] publicKey);
    /// <summary>True once after the user has asked for it, so that nobody can try several times.</summary>
    bool TakePairing();
    /// <summary>Waits until the user has compared the code. True when it was the same, and then the key has to be trusted from now on.</summary>
    bool Confirm(string pc, string code, byte[] publicKey);
    /// <summary>Something else is behind this path now.</summary>
    void Changed(string realPath);
    void Log(string text);
    /// <summary>What was logged last.</summary>
    string Report();
    /// <summary>Takes a new version of the app. What it gives back installs that, and usually ends the app.</summary>
    Action PrepareUpdate(Stream package);
    /// <summary>Keeps the phone awake until it is disposed.</summary>
    IDisposable KeepAwake();
}

public sealed class LinkServer : IDisposable
{
    public const int DefaultPort = 47110;
    internal const int Version = 1;
    /// <summary>After so many bytes the sender waits for a word. An error is told then, and not after all of a large file.</summary>
    internal const int Window = 1 << 24;
    private const int MostConnections = 32;
    private static readonly TimeSpan ForHandshake = TimeSpan.FromSeconds(10), ForData = TimeSpan.FromMinutes(1), ForRequest = TimeSpan.FromMinutes(10);

    private readonly X509Certificate2 _certificate;
    private readonly byte[] _certificateHash;
    private readonly ILinkHost _host;
    private readonly TcpListener _listener;
    private readonly HashSet<TcpClient> _open = [];
    /// <summary>Who writes which file at the moment.</summary>
    private readonly Dictionary<string, TcpClient> _writers = [];
    private volatile bool _isOver;

    public LinkServer(X509Certificate2 certificate, ILinkHost host, int port = DefaultPort)
    {
        (_certificate, _certificateHash, _host) = (certificate, Trust.HashOf(certificate), host);
        // Not IPv6: that address of a phone can often be reached from the whole internet.
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        new Thread(Accept) { IsBackground = true, Name = "Aleste Link" }.Start();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Only computers in the own network, and this one.</summary>
    internal static bool IsNear(IPAddress address) => IPAddress.IsLoopback(address) || address.GetAddressBytes() is [10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..] or [169, 254, ..];

    private void Accept()
    {
        while (!_isOver)
        {
            TcpClient client;
            try { client = _listener.AcceptTcpClient(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (_isOver) return;
                Thread.Sleep(200);
                continue;
            }
            bool isTaken;
            lock (_open) isTaken = !_isOver && _open.Count < MostConnections && client.Client.RemoteEndPoint is IPEndPoint from && IsNear(from.Address) && _open.Add(client);
            if (isTaken) new Thread(() => Serve(client)) { IsBackground = true, Name = "Aleste Link connection" }.Start();
            else
            {
                if (!_isOver) _host.Log("A connection was refused: there are too many, or it does not come from the own network.");
                client.Dispose();
            }
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            Wait(client, ForHandshake);
            using var tls = new SslStream(client.GetStream());
            tls.AuthenticateAsServer(_certificate);
            using var wire = new Wire(tls);
            if (!Admit(wire, client)) return;
            while (!_isOver)
            {
                Wait(client, ForRequest);
                var (kind, payload) = wire.Receive();
                Wait(client, ForData);
                using (_host.KeepAwake()) Answer(wire, client, kind, payload);
            }
        }
        catch (LostException e) when (e.InnerException is EndOfStreamException) { } // the PC is done
        catch (Exception e) { if (!_isOver) _host.Log($"Connection ended: {e.Message}"); }
        finally
        {
            lock (_open) _open.Remove(client);
            client.Dispose();
        }
    }

    private static void Wait(TcpClient client, TimeSpan time) => client.ReceiveTimeout = client.SendTimeout = (int)time.TotalMilliseconds;

    private bool Admit(Wire wire, TcpClient client)
    {
        byte[] nonce = Trust.Nonce();
        wire.Send(Kind.Challenge, w => { w.Write(Version); w.Write(nonce); });
        var (kind, payload) = wire.Receive();
        using BinaryReader reader = Wire.Reader(payload);
        if (kind == Kind.Proof)
        {
            byte[] key = Bytes(reader), signature = Bytes(reader);
            if (!_host.IsTrusted(key) || !Trust.IsSigned(key, nonce, _certificateHash, signature)) return Refuse("This PC is not paired with the phone.");
        }
        else if (kind == Kind.PairStart)
        {
            string pc = reader.ReadString();
            byte[] key = Bytes(reader), commit = Bytes(reader);
            if (!_host.TakePairing()) return Refuse("Tap \"Pair a PC\" on the phone first.");
            wire.Send(Kind.PairNonce, w => w.Write(nonce));
            byte[] nonceOfPc = wire.Expect(Kind.PairReveal).ToArray();
            if (nonceOfPc.Length != Trust.NonceLength || !CryptographicOperations.FixedTimeEquals(commit, Trust.Commit(nonceOfPc, key))) return Refuse("The pairing was disturbed.");
            Wait(client, TimeSpan.FromMinutes(3));
            if (!_host.Confirm(pc, Trust.Code(_certificateHash, key, nonceOfPc, nonce), key)) return Refuse("The pairing was refused on the phone.");
        }
        else return false;
        wire.Send(Kind.Ok, w => { w.Write(_host.Name); w.Write(_host.Id); w.Write(_host.Version); });
        return true;

        bool Refuse(string why)
        {
            _host.Log(why);
            Fail(wire, Problem.Denied, why);
            return false;
        }
    }

    internal static byte[] Bytes(BinaryReader reader) => reader.ReadBytes(reader.ReadUInt16());

    internal static void Put(BinaryWriter writer, byte[] bytes)
    {
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }

    private static void Fail(Wire wire, Problem problem, string message) => wire.Send(Kind.Error, w => { w.Write((byte)problem); w.Write(message); });

    /// <summary>Errors of files are told to the PC. Those of the connection end it, and they must not be taken for the others.</summary>
    private void Answer(Wire wire, TcpClient client, Kind kind, ArraySegment<byte> payload)
    {
        using BinaryReader reader = Wire.Reader(payload);
        switch (kind)
        {
            case Kind.List: List(wire, reader.ReadString()); break;
            case Kind.Read: Read(wire, reader.ReadString(), reader.ReadInt64()); break;
            case Kind.Write: Write(wire, client, reader.ReadString(), reader.ReadString(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadBoolean() ? Entry.Read(reader) : null); break;
            case Kind.Get:
                if (Try(wire, () => _host.Files.Get(reader.ReadString()), out Entry? entry)) wire.Send(Kind.Ok, w => { w.Write(entry is not null); entry?.Write(w); });
                break;
            case Kind.FreeSpace:
                if (Try(wire, () => _host.Files.FreeSpace(reader.ReadString()), out long free)) wire.Send(Kind.Ok, w => w.Write(free));
                break;
            case Kind.Hash:
                if (Try(wire, () => _host.Files.Hash(reader.ReadString(), reader.ReadInt64()), out byte[]? hash)) wire.Send(Kind.Ok, w => w.Write(hash!));
                break;
            case Kind.Update:
                string sent = reader.ReadString();
                if (!Try(wire, () =>
                {
                    Action prepared;
                    using (FileStream package = _host.Files.OpenRead(sent)) prepared = _host.PrepareUpdate(package);
                    _host.Changed(_host.Files.Delete(sent));
                    return prepared;
                }, out Action? install)) break;
                wire.Send(Kind.Ok); // first, because the app ends with it
                install!();
                break;
            case Kind.Report: wire.Send(Kind.Ok, w => w.Write(_host.Report())); break;
            case Kind.SetDate:
                Do(() => _host.Files.SetDate(reader.ReadString(), Entry.TimeOf(reader.ReadInt64()) ?? throw new ArgumentException("The date is missing.")));
                break;
            case Kind.MakeDirectory:
                Do(() => _host.Files.MakeDirectory(reader.ReadString()));
                break;
            case Kind.Rename:
                Do(() =>
                {
                    var (old, now) = _host.Files.Rename(reader.ReadString(), reader.ReadString());
                    _host.Changed(old);
                    _host.Changed(now);
                });
                break;
            case Kind.Delete:
                Do(() => _host.Changed(_host.Files.Delete(reader.ReadString())));
                break;
            default: throw new InvalidDataException($"Unknown request {kind}.");
        }

        void Do(Action action)
        {
            if (Try(wire, () => { action(); return true; }, out _)) wire.Send(Kind.Ok);
        }
    }

    private static bool Try<T>(Wire wire, Func<T> action, out T? result)
    {
        try
        {
            result = action();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            result = default;
            Fail(wire, e);
            return false;
        }
    }

    private static void Fail(Wire wire, Exception e) => Fail(wire, e switch
    {
        LinkException known => known.Problem,
        FileNotFoundException or DirectoryNotFoundException => Problem.NotFound,
        UnauthorizedAccessException => Problem.Denied,
        _ => Problem.Other,
    }, e.Message);

    private void List(Wire wire, string path)
    {
        const int most = 500; // names have at most 255 characters, but paths can be long
        using IEnumerator<Entry> entries = _host.Files.List(path).GetEnumerator();
        var some = new List<Entry>();
        int size = 0;
        while (true)
        {
            if (!Try(wire, entries.MoveNext, out bool isMore)) return;
            if (some.Count > 0 && (!isMore || some.Count == most || size > Wire.MaxPayload / 2))
            {
                wire.Send(Kind.Data, w => { w.Write(some.Count); some.ForEach(e => e.Write(w)); });
                some.Clear();
                size = 0;
            }
            if (!isMore) break;
            some.Add(entries.Current);
            size += 3 * (entries.Current.Path.Length + entries.Current.Name.Length) + 32;
        }
        wire.Send(Kind.End);
    }

    private void Read(Wire wire, string path, long offset)
    {
        if (!Try(wire, () => { FileStream opened = _host.Files.OpenRead(path); opened.Position = offset; return opened; }, out FileStream? file)) return;
        using (file)
        {
            wire.Send(Kind.Ok, w => w.Write(file!.Length));
            while (true)
            {
                if (!Try(wire, () => file!.Read(wire.Room), out int count)) return;
                if (count == 0) break;
                wire.SendRoom(Kind.Data, count);
            }
        }
        wire.Send(Kind.End);
    }

    /// <summary>
    /// When the PC comes again after its connection broke, the old one can still wait for data here and hold the file. The new one takes it over.
    /// </summary>
    private (FileStream Part, string Real) TakePart(TcpClient client, string key, Func<(FileStream, string)> open)
    {
        for (int i = 0; ; i++)
        {
            lock (_writers)
            {
                if (!_writers.TryGetValue(key, out TcpClient? other))
                {
                    var part = open();
                    _writers[key] = client;
                    return part;
                }
                other.Dispose();
            }
            if (i == 100) throw new IOException("Another connection still writes this file.");
            Thread.Sleep(50);
        }
    }

    private void Write(Wire wire, TcpClient client, string directory, string name, long size, long modified, Entry? replaces)
    {
        string key = $"{directory}/{name}".ToUpperInvariant();
        bool isTaken = false;
        try
        {
            Write(wire, () =>
            {
                var part = TakePart(client, key, () => _host.Files.OpenPart(directory, name, size, modified, replaces));
                isTaken = true;
                return part;
            }, size, modified, replaces);
        }
        finally
        {
            if (isTaken) lock (_writers) _writers.Remove(key);
        }
    }

    private void Write(Wire wire, Func<(FileStream, string)> open, long size, long modified, Entry? replaces)
    {
        FileStream? part = null;
        string real = "";
        // An unfinished copy stays when the connection breaks, so that it can go on later. It goes when the PC gives up or the phone has an error.
        if (!Try(wire, () =>
        {
            (part, real) = open();
            try { return FileStore.Hash(part, part.Length); }
            catch { part.Dispose(); throw; }
        }, out byte[]? hash)) return;
        using (part)
        {
            wire.Send(Kind.Ok, w => { w.Write(part!.Length); w.Write(hash!); });
            long offset = BitConverter.ToInt64(wire.Expect(Kind.Ok));
            if (offset != 0 && offset != part!.Length) throw new InvalidDataException("The copy cannot be continued there.");
            Exception? error = null;
            Attempt(() => { part!.SetLength(offset); part.Position = offset; });
            for (long done = offset, waiting = 0; ;)
            {
                var (kind, payload) = wire.Receive();
                if (kind == Kind.Data)
                {
                    if ((done += payload.Count) > size) error ??= new IOException("More came than was announced.");
                    Attempt(() => part!.Write(payload));
                    if ((waiting += payload.Count) < Window) continue;
                    waiting = 0;
                    if (error is null) wire.Send(Kind.Ok);
                    else { Drop(); Fail(wire, error); return; }
                }
                else if (kind == Kind.End)
                {
                    if (done != size) error ??= new IOException("The file has another size than was announced.");
                    Attempt(() => FileStore.Finish(part!, real, Entry.TimeOf(modified), replaces));
                    if (error is null) { _host.Changed(real); wire.Send(Kind.Ok); }
                    else { Drop(); Fail(wire, error); }
                    return;
                }
                else if (kind == Kind.Abort) { Drop(); wire.Send(Kind.Ok); return; }
                else throw new InvalidDataException($"{kind} came in the middle of a file.");
            }

            void Attempt(Action action)
            {
                if (error is not null) return;
                try { action(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = e; }
            }

            void Drop()
            {
                part!.Dispose();
                try { File.Delete(part.Name); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _host.Log($"An unfinished copy stays: {e.Message}"); }
            }
        }
    }

    public void Dispose()
    {
        _isOver = true;
        _listener.Stop();
        lock (_open) foreach (TcpClient client in _open) client.Dispose();
    }
}
