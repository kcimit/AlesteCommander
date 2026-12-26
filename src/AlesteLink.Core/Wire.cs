using System.Buffers.Binary;
using System.Text;

namespace AlesteLink.Core;

public enum Kind : byte
{
    // Opening a connection
    Challenge = 1, Proof, PairStart, PairNonce, PairReveal,
    // Requests
    List = 20, Get, Read, Write, MakeDirectory, Rename, Delete, FreeSpace, Hash, Update, SetDate, Report,
    // Answers and contents
    Ok = 60, Error, Data, End, Abort,
}

public enum Problem : byte { Other, NotFound, Exists, Denied }

/// <summary>What the other side has refused. The connection can still be used after it.</summary>
public sealed class LinkException(Problem problem, string message) : IOException(message)
{
    public Problem Problem { get; } = problem;
}

/// <summary>The connection is gone. A new one can go on where this one has stopped.</summary>
public sealed class LostException(Exception inner) : IOException($"The connection was lost: {inner.Message}", inner);

/// <summary>Sends and receives frames: length, kind, contents. For one thread.</summary>
public sealed class Wire(Stream stream) : IDisposable
{
    public const int MaxPayload = 1 << 18;
    private const int Header = 5;
    private readonly byte[] _out = new byte[Header + MaxPayload];
    private readonly byte[] _in = new byte[MaxPayload];
    private readonly byte[] _header = new byte[Header];

    /// <summary>Where contents can be put for <see cref="SendRoom"/>, so that they need not be copied.</summary>
    public ArraySegment<byte> Room => new(_out, Header, MaxPayload);

    public void SendRoom(Kind kind, int count)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_out, count);
        _out[4] = (byte)kind;
        try
        {
            stream.Write(_out, 0, Header + count);
            stream.Flush();
        }
        catch (Exception e) when (IsLost(e)) { throw new LostException(e); }
    }

    public void Send(Kind kind, Action<BinaryWriter>? fill = null)
    {
        using var room = new MemoryStream(_out, Header, MaxPayload);
        using var writer = new BinaryWriter(room, Encoding.UTF8);
        fill?.Invoke(writer);
        writer.Flush();
        SendRoom(kind, (int)room.Position);
    }

    private static bool IsLost(Exception e) => e is IOException or ObjectDisposedException or InvalidOperationException;

    private void Fill(byte[] buffer, int count)
    {
        try { stream.ReadExactly(buffer, 0, count); }
        catch (Exception e) when (IsLost(e)) { throw new LostException(e); }
    }

    /// <summary>The contents are only good until the next call.</summary>
    public (Kind Kind, ArraySegment<byte> Payload) Receive()
    {
        Fill(_header, Header);
        int length = BinaryPrimitives.ReadInt32LittleEndian(_header);
        if (length is < 0 or > MaxPayload) throw new InvalidDataException("The other side does not speak the language of Aleste Link.");
        Fill(_in, length);
        return ((Kind)_header[4], new ArraySegment<byte>(_in, 0, length));
    }

    /// <summary>Receives a frame that has to be of this kind. An error from the other side is thrown.</summary>
    public ArraySegment<byte> Expect(Kind kind)
    {
        var (got, payload) = Receive();
        if (got == Kind.Error) throw ErrorIn(payload);
        return got == kind ? payload : throw new InvalidDataException($"{kind} was expected, but {got} came.");
    }

    public static LinkException ErrorIn(ArraySegment<byte> payload)
    {
        using BinaryReader reader = Reader(payload);
        return new LinkException((Problem)reader.ReadByte(), reader.ReadString());
    }

    public static BinaryReader Reader(ArraySegment<byte> payload) => new(new MemoryStream(payload.Array!, payload.Offset, payload.Count, writable: false), Encoding.UTF8);

    public void Dispose() => stream.Dispose();
}

/// <param name="Path">Names with "/" between them. The first one is a storage.</param>
/// <param name="IsLink">Leads somewhere else, so whoever goes through directories leaves it out.</param>
public sealed record Entry(string Path, string Name, bool IsDirectory, long Size, DateTime? ModifiedUtc, bool IsLink = false)
{
    /// <summary>Some file systems, such as exFAT, only keep every other second.</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);

    public bool HasDateOf(Entry other) => (ModifiedUtc - other.ModifiedUtc)?.Duration() <= Tolerance;
    public bool IsNewerThan(Entry other) => ModifiedUtc - other.ModifiedUtc > Tolerance;

    internal void Write(BinaryWriter writer)
    {
        writer.Write(Path);
        writer.Write(Name);
        writer.Write(IsDirectory);
        writer.Write(Size);
        writer.Write(ModifiedUtc?.Ticks ?? 0);
        writer.Write(IsLink);
    }

    internal static Entry Read(BinaryReader reader) =>
        new(reader.ReadString(), reader.ReadString(), reader.ReadBoolean(), reader.ReadInt64(), TimeOf(reader.ReadInt64()), reader.ReadBoolean());

    internal static DateTime? TimeOf(long ticks) => ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
}
