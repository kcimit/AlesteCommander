using System.Collections.Concurrent;
using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Devices;

/// <summary>
/// The order in which the connections to one device get their turn. While a phone receives a file, it refuses everything else, also over other connections. So a file is sent alone,
/// all else goes side by side, and nobody is passed by: a copy of many files would otherwise begin the next one before a listing gets its chance.
/// </summary>
internal sealed class DeviceTurns
{
    private static readonly ConcurrentDictionary<string, DeviceTurns> All = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _gate = new();
    private readonly LinkedList<Turn> _waiting = [];
    private int _sharing;
    private bool _isTaken;

    /// <summary>For tests: how many wait for their turn.</summary>
    internal int Waiting { get { lock (_gate) return _waiting.Count; } }

    /// <summary>A phone in the network can do several things at once, so there nobody waits for others.</summary>
    public static DeviceTurns Of(string address) => LinkPhones.IsOne(address) ? new DeviceTurns() : All.GetOrAdd(address, _ => new DeviceTurns());

    /// <summary>Waits as long as necessary. The turn ends when it is disposed.</summary>
    /// <param name="alone">For sending a file.</param>
    public IDisposable Take(bool alone, CancellationToken ct)
    {
        var turn = new Turn(this, alone);
        lock (_gate)
        {
            _waiting.AddLast(turn);
            Next();
        }
        try { turn.Begun.Wait(ct); }
        catch (OperationCanceledException)
        {
            turn.Dispose();
            throw;
        }
        return turn;
    }

    private void Next()
    {
        while (_waiting.First is { Value: var turn } && !_isTaken && (!turn.IsAlone || _sharing == 0))
        {
            _waiting.RemoveFirst();
            if (turn.IsAlone) _isTaken = true; else _sharing++;
            turn.Begun.Set();
        }
    }

    private sealed class Turn(DeviceTurns turns, bool alone) : IDisposable
    {
        private bool _isOver;
        public bool IsAlone => alone;
        public ManualResetEventSlim Begun { get; } = new();

        public void Dispose()
        {
            lock (turns._gate)
            {
                if (_isOver) return;
                _isOver = true;
                if (!Begun.IsSet) turns._waiting.Remove(this);
                else if (alone) turns._isTaken = false;
                else turns._sharing--;
                turns.Next();
            }
        }
    }
}

/// <summary>A connection that waits for its turn before it asks the device for anything.</summary>
internal sealed class DeviceInTurn : IDeviceConnection
{
    private static int _sending;
    /// <summary>True while a file is sent to a device.</summary>
    public static bool IsSending => Volatile.Read(ref _sending) > 0;

    private readonly DeviceTurns _turns;
    private readonly CancellationToken _ct;
    /// <summary>1 when others have to wait while a file is sent.</summary>
    private readonly int _holdsUp;
    private readonly IDeviceConnection _device;
    private IDisposable? _turn;
    /// <summary>What this connection does at the moment. Whoever has a turn must not wait behind one who waits for its end.</summary>
    private int _depth;

    /// <summary>Has the turn when it is open, until it is given back with <see cref="LetOthers"/>: between two questions, a whole file can be sent.</summary>
    public DeviceInTurn(string address, Func<string, CancellationToken, IDeviceConnection> connect, CancellationToken ct)
    {
        (_turns, _ct, _holdsUp) = (DeviceTurns.Of(address), ct, LinkPhones.IsOne(address) ? 0 : 1);
        _turn = Begin();
        try { _device = connect(address, ct); }
        catch
        {
            LetOthers();
            throw;
        }
    }

    /// <summary>From now on others can come between two steps.</summary>
    public void LetOthers()
    {
        _turn?.Dispose();
        _turn = null;
    }

    private Step Begin()
    {
        IDisposable? turn = _depth == 0 ? _turns.Take(alone: false, _ct) : null;
        _depth++;
        return new Step(this, turn);
    }

    private sealed class Step(DeviceInTurn owner, IDisposable? turn) : IDisposable
    {
        private bool _isOver;

        public void Dispose()
        {
            if (_isOver) return;
            _isOver = true;
            owner._depth--;
            turn?.Dispose();
        }
    }

    private T InTurn<T>(Func<T> action)
    {
        using (Begin()) return action();
    }

    /// <summary>A phone does not refuse a name that is too long: it gives no answer for half a minute, and the connection is of no use after that.</summary>
    private static string Checked(string name) => LongNames.IsTooLong(name) ? throw new IOException(LongNames.ForDevice(name) + "\n\n" + name) : name;

    public bool IsWireless => _holdsUp == 0;
    public string? Name => InTurn(() => _device.Name);
    public string? Serial => InTurn(() => _device.Serial);
    public DeviceEntry? Get(string id) => InTurn(() => _device.Get(id));
    public string MakeDirectory(string directory, string name) => InTurn(() => _device.MakeDirectory(directory, Checked(name)));
    public void Rename(string id, string name) { using (Begin()) _device.Rename(id, Checked(name)); }
    public void Delete(string id) { using (Begin()) _device.Delete(id); }
    public long? FreeSpace(string storage) => InTurn(() => _device.FreeSpace(storage));

    public IEnumerable<DeviceEntry> List(string? directory)
    {
        using (Begin())
            foreach (DeviceEntry entry in _device.List(directory)) yield return entry;
    }

    public Stream Read(string file)
    {
        Step step = Begin();
        try { return new Data(_device.Read(file), step); }
        catch
        {
            step.Dispose();
            throw;
        }
    }

    public string Write(string directory, string name, long size, DateTime? modifiedUtc, Func<byte[], int> read)
    {
        if (_depth > 0) throw new InvalidOperationException("Nothing can be sent while this connection does something else.");
        name = Checked(name);
        using (_turns.Take(alone: true, _ct))
        {
            Interlocked.Add(ref _sending, _holdsUp);
            try { return _device.Write(directory, name, size, modifiedUtc, read); }
            finally { Interlocked.Add(ref _sending, -_holdsUp); }
        }
    }

    public void Dispose()
    {
        try { _device.Dispose(); }
        finally { LetOthers(); }
    }

    /// <summary>The turn lasts until the file is closed.</summary>
    private sealed class Data(Stream data, IDisposable step) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => data.Read(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                try { data.Dispose(); }
                finally { step.Dispose(); }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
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
