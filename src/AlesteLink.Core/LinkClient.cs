using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace AlesteLink.Core;

/// <summary>The side of the PC. For one thread; only the token may come from others.</summary>
public sealed class LinkClient : IDisposable, ISide
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(3), ToWakeUp = TimeSpan.FromSeconds(20), BetweenQuestions = TimeSpan.FromSeconds(3);
    private TcpClient _client = new() { NoDelay = true };
    private readonly CancellationTokenRegistration _cancel;
    private readonly CancellationToken _ct;
    private readonly Wire _wire;
    private bool _isReading;

    public string Name { get; private set; } = "";
    public string Id { get; private set; } = "";
    public string Version { get; private set; } = "";
    /// <summary>By this hash the phone is known from now on.</summary>
    public byte[] CertificateHash { get; private set; } = [];

    /// <summary>Opens a connection to a phone that is paired.</summary>
    public LinkClient(string address, int port, ECDsa key, byte[] certificateHash, CancellationToken ct = default) : this(address, port, certificateHash, ct)
    {
        try
        {
            byte[] nonce = Challenge();
            _wire.Send(Kind.Proof, w => { LinkServer.Put(w, key.ExportSubjectPublicKeyInfo()); LinkServer.Put(w, Trust.Sign(key, nonce, CertificateHash)); });
            Welcome();
        }
        catch { Dispose(); throw; }
    }

    private LinkClient(string address, int port, byte[]? certificateHash, CancellationToken ct)
    {
        _ct = ct;
        try
        {
            Reach(address, port, ct);
            // A moment later, so that what is unfinished can still be given up in good order.
            _cancel = ct.Register(() => Task.Delay(Grace).ContinueWith(_ => _client.Dispose()));
            _client.ReceiveTimeout = _client.SendTimeout = 60_000;
            var tls = new SslStream(_client.GetStream(), false, (_, certificate, _, _) =>
            {
                if (certificate is null) return false;
                CertificateHash = Trust.HashOf(certificate);
                return certificateHash is null || CryptographicOperations.FixedTimeEquals(CertificateHash, certificateHash);
            });
            _wire = new Wire(tls);
            try { tls.AuthenticateAsClient("aleste-link"); }
            catch (IOException e) { throw new LostException(e); }
        }
        catch { Dispose(); throw; }
    }

    /// <summary>
    /// A phone in deep sleep does not answer at first, and Windows takes that for a computer that is not there. It can need more than ten seconds to wake up.
    /// It is asked anew every few seconds, because Windows itself asks less and less often. When the app is turned off, the phone says so at once.
    /// </summary>
    private void Reach(string address, int port, CancellationToken ct)
    {
        long end = Environment.TickCount64 + (long)ToWakeUp.TotalMilliseconds;
        while (true)
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
            patience.CancelAfter(BetweenQuestions);
            try { _client.ConnectAsync(address, port, patience.Token).AsTask().GetAwaiter().GetResult(); return; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.HostUnreachable or SocketError.HostDown or SocketError.NetworkUnreachable or SocketError.TimedOut) { Task.Delay(300, ct).GetAwaiter().GetResult(); }
            catch (SocketException e) { throw new IOException($"The phone cannot be reached at {address}: {e.Message}", e); }
            if (Environment.TickCount64 > end) throw new IOException($"The phone does not answer at {address}. Is Aleste Link turned on there?");
            _client.Dispose();
            _client = new TcpClient { NoDelay = true };
        }
    }

    /// <summary>Pairs with a phone that waits for it. The phone may only be trusted after the user has seen the same code on both sides.</summary>
    public static LinkClient Pair(string address, int port, ECDsa key, string nameOfPc, Action<string> showCode, CancellationToken ct = default)
    {
        var client = new LinkClient(address, port, null, ct);
        try
        {
            client.Challenge();
            byte[] nonce = Trust.Nonce(), publicKey = key.ExportSubjectPublicKeyInfo();
            client._wire.Send(Kind.PairStart, w => { w.Write(nameOfPc); LinkServer.Put(w, publicKey); LinkServer.Put(w, Trust.Commit(nonce, publicKey)); });
            byte[] nonceOfPhone = client._wire.Expect(Kind.PairNonce).ToArray();
            client._wire.Send(Kind.PairReveal, w => w.Write(nonce));
            showCode(Trust.Code(client.CertificateHash, publicKey, nonce, nonceOfPhone));
            client._client.ReceiveTimeout = 180_000;
            client.Welcome();
            client._client.ReceiveTimeout = 60_000;
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private byte[] Challenge()
    {
        using BinaryReader reader = Wire.Reader(_wire.Expect(Kind.Challenge));
        int version = reader.ReadInt32();
        return version == LinkServer.Version ? reader.ReadBytes(Trust.NonceLength) : throw new IOException($"The app on the phone has another version ({version}).");
    }

    private void Welcome()
    {
        using BinaryReader reader = Wire.Reader(_wire.Expect(Kind.Ok));
        (Name, Id, Version) = (reader.ReadString(), reader.ReadString(), reader.ReadString());
    }

    /// <summary>False after a file was not read to its end: what is left of it would be taken for the next answer.</summary>
    public bool IsUsable => !_isReading;

    private void Begin()
    {
        _ct.ThrowIfCancellationRequested();
        if (_isReading) throw new InvalidOperationException("A file is still being read through this connection.");
    }

    private BinaryReader Ask(Kind kind, Action<BinaryWriter> fill)
    {
        Begin();
        _wire.Send(kind, fill);
        return Wire.Reader(_wire.Expect(Kind.Ok));
    }

    IEnumerable<Entry> ISide.List(string path) => List(path);

    /// <summary>With "" these are the storages.</summary>
    public List<Entry> List(string path)
    {
        Begin();
        _wire.Send(Kind.List, w => w.Write(path));
        var entries = new List<Entry>();
        while (true)
        {
            var (kind, payload) = _wire.Receive();
            if (kind == Kind.End) return entries;
            if (kind == Kind.Error) throw Wire.ErrorIn(payload);
            if (kind != Kind.Data) throw new InvalidDataException($"{kind} came in a list.");
            using BinaryReader reader = Wire.Reader(payload);
            for (int count = reader.ReadInt32(); count > 0; count--) entries.Add(Entry.Read(reader));
        }
    }

    public Entry? Get(string path)
    {
        using BinaryReader reader = Ask(Kind.Get, w => w.Write(path));
        return reader.ReadBoolean() ? Entry.Read(reader) : null;
    }

    public long FreeSpace(string path) { using BinaryReader reader = Ask(Kind.FreeSpace, w => w.Write(path)); return reader.ReadInt64(); }
    public void MakeDirectory(string path) => Ask(Kind.MakeDirectory, w => w.Write(path)).Dispose();
    public void Rename(string path, string name) => Ask(Kind.Rename, w => { w.Write(path); w.Write(name); }).Dispose();
    public void Delete(string path) => Ask(Kind.Delete, w => w.Write(path)).Dispose();

    /// <summary>Installs a package that was sent before, and removes the file. The connection ends with it.</summary>
    public void Update(string path) => Ask(Kind.Update, w => w.Write(path)).Dispose();

    /// <summary>What the app has logged, such as when the Wi-Fi was lost.</summary>
    public string Report() { using BinaryReader reader = Ask(Kind.Report, _ => { }); return reader.ReadString(); }

    public void SetDate(string path, DateTime modifiedUtc) => Ask(Kind.SetDate, w => { w.Write(path); w.Write(modifiedUtc.Ticks); }).Dispose();

    /// <summary>SHA-256 of a file as it is on the phone, or of its first bytes.</summary>
    public byte[] Hash(string path, long length = -1)
    {
        // The phone reads all of the file before it answers.
        _client.ReceiveTimeout = 600_000;
        try { using BinaryReader reader = Ask(Kind.Hash, w => { w.Write(path); w.Write(length); }); return reader.ReadBytes(32); }
        finally { _client.ReceiveTimeout = 60_000; }
    }

    /// <summary>Reads a file into a stream, from an offset on, so that a copy can be continued.</summary>
    public void Read(string path, Stream target, long offset = 0, Action<long>? progress = null)
    {
        using Stream source = OpenRead(path, offset);
        byte[] buffer = new byte[Wire.MaxPayload];
        for (int count; (count = source.Read(buffer, 0, buffer.Length)) > 0;)
        {
            target.Write(buffer, 0, count);
            progress?.Invoke(count);
        }
    }

    /// <summary>Nothing else can be done before it is read to its end. Whoever closes it earlier needs a new connection.</summary>
    public Stream OpenRead(string path, long offset = 0)
    {
        long left;
        using (BinaryReader reader = Ask(Kind.Read, w => { w.Write(path); w.Write(offset); })) left = reader.ReadInt64() - offset;
        _isReading = true;
        _client.ReceiveTimeout = 15_000; // the phone only has to read on
        return new Incoming(this, left);
    }

    private sealed class Incoming(LinkClient client, long left) : Stream
    {
        private ArraySegment<byte> _rest = ArraySegment<byte>.Empty;
        private bool _isOver;

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (_rest.Count == 0 && !_isOver)
            {
                client._ct.ThrowIfCancellationRequested();
                var (kind, payload) = client._wire.Receive();
                if (kind is Kind.End or Kind.Error)
                {
                    (_isOver, client._isReading, client._client.ReceiveTimeout) = (true, false, 60_000);
                    if (kind == Kind.Error) throw Wire.ErrorIn(payload);
                    if (left != 0) throw new IOException("The file has changed while it was read.");
                }
                else if (kind != Kind.Data) throw new InvalidDataException($"{kind} came in the middle of a file.");
                else left -= (_rest = payload).Count;
            }
            count = Math.Min(count, _rest.Count);
            _rest[..count].CopyTo(buffer, offset);
            _rest = _rest[count..];
            return count;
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

    /// <summary>Makes a new file. When an earlier try broke off, only the rest is sent, after what is there was compared.</summary>
    /// <param name="replaces">The file that may be replaced, as it was when it was compared. Without it, nothing may be there.</param>
    /// <param name="source">When it cannot seek, it is always sent from the beginning.</param>
    /// <returns>How many bytes did not have to be sent again.</returns>
    public long Write(string directory, string name, Stream source, DateTime? modifiedUtc, Action<long>? progress = null, Entry? replaces = null)
    {
        Begin();
        long size = source.Length, there;
        _client.ReceiveTimeout = 600_000; // the phone reads what it has already
        using (BinaryReader reader = Ask(Kind.Write, w => { w.Write(directory); w.Write(name); w.Write(size); w.Write(modifiedUtc?.Ticks ?? 0); w.Write(replaces is not null); replaces?.Write(w); }))
        {
            there = reader.ReadInt64();
            if (source.CanSeek) source.Position = 0;
            if (there > 0 && !source.CanSeek) there = 0;
            if (there > 0 && !FileStore.Hash(source, there).AsSpan().SequenceEqual(reader.ReadBytes(32))) there = 0;
        }
        _client.ReceiveTimeout = 60_000;
        _wire.Send(Kind.Ok, w => w.Write(there));
        if (source.CanSeek) source.Position = there;
        for (long waiting = 0; ;)
        {
            int count;
            try
            {
                _ct.ThrowIfCancellationRequested();
                count = source.Read(_wire.Room);
            }
            catch
            {
                _wire.Send(Kind.Abort);
                _wire.Expect(Kind.Ok);
                throw;
            }
            if (count == 0) break;
            _wire.SendRoom(Kind.Data, count);
            progress?.Invoke(count);
            if ((waiting += count) < LinkServer.Window) continue;
            waiting = 0;
            _wire.Expect(Kind.Ok);
        }
        _wire.Send(Kind.End);
        _wire.Expect(Kind.Ok);
        return there;
    }

    public void Dispose()
    {
        _cancel.Dispose();
        _wire?.Dispose();
        _client.Dispose();
    }
}
