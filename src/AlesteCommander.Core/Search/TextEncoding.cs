using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Search;

public static class TextEncoding
{
    static TextEncoding() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static readonly Encoding Utf8 = new UTF8Encoding(false);
    public static readonly Encoding Utf8Bom = new UTF8Encoding(true);
    public static Encoding Ansi => Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage is > 0 and not 65001 and var page ? page : 1252);
    public static Encoding Oem => Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage is > 1 and not 65001 and var page ? page : 437);

    private const int SampleSize = 8192;

    /// <summary>Guesses from the first bytes.</summary>
    /// <param name="open">True when they are plain ASCII and more follows. Then UTF-8 is returned, but only DetectBehind can tell.</param>
    public static Encoding Detect(SafeFileHandle file, out bool open)
    {
        byte[] sample = new byte[SampleSize];
        int length = RandomAccess.Read(file, sample, 0);
        Encoding encoding = Detect(sample.AsSpan(0, length), length == sample.Length);
        open = length == sample.Length && encoding == Utf8 && Ascii.IsValid(sample);
        return encoding;
    }

    /// <summary>For a file that begins with plain ASCII: the first other character decides, however late it comes.</summary>
    public static Encoding DetectBehind(SafeFileHandle file, CancellationToken ct)
    {
        byte[] buffer = new byte[1 << 16];
        int read;
        for (long offset = SampleSize; (read = RandomAccess.Read(file, buffer, offset)) > 0; offset += read)
        {
            ct.ThrowIfCancellationRequested();
            int at = buffer.AsSpan(0, read).IndexOfAnyExceptInRange((byte)0, (byte)0x7F);
            if (at < 0) continue;
            int length = RandomAccess.Read(file, buffer.AsSpan(0, SampleSize), offset + at);
            return IsUtf8(buffer.AsSpan(0, length), length == SampleSize) ? Utf8 : Ansi;
        }
        return Utf8;
    }

    public static Encoding Detect(ReadOnlySpan<byte> sample, bool truncated = false)
    {
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return Utf8Bom;
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return Encoding.Unicode;
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return Encoding.BigEndianUnicode;

        // Mostly Latin UTF-16 without a mark has zeros in nearly every second byte.
        int evenZeros = 0, oddZeros = 0;
        for (int i = 0; i < sample.Length; i++)
            if (sample[i] == 0) { if ((i & 1) == 0) evenZeros++; else oddZeros++; }
        if (sample.Length >= 4)
        {
            int pairs = sample.Length / 2;
            if (oddZeros > pairs * 0.7 && evenZeros < pairs * 0.1) return Encoding.Unicode;
            if (evenZeros > pairs * 0.7 && oddZeros < pairs * 0.1) return Encoding.BigEndianUnicode;
        }
        if (evenZeros + oddZeros > 0) return Encoding.Latin1;
        return IsUtf8(sample, truncated) ? Utf8 : Ansi;
    }

    private static bool IsUtf8(ReadOnlySpan<byte> sample, bool truncated)
    {
        if (truncated)
        {
            // Do not let a character that is cut at the end of the sample spoil the check.
            int end = sample.Length;
            while (end > 0 && sample.Length - end < 4 && (sample[end - 1] & 0xC0) == 0x80) end--;
            if (end > 0 && sample[end - 1] >= 0xC0) end--;
            sample = sample[..end];
        }
        return System.Text.Unicode.Utf8.IsValid(sample);
    }

    public static bool LooksBinary(ReadOnlySpan<byte> sample)
    {
        Encoding encoding = Detect(sample, true);
        if (encoding is UnicodeEncoding) return false;
        return sample.Contains((byte)0);
    }
}
