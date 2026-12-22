using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AlesteCommander.Native;

/// <summary>Drawings in the old formats of Windows (EMF and WMF), which many Word documents contain. Windows itself still draws them, WPF does not.</summary>
internal static class Metafile
{
    /// <summary>The drawing on white paper, or null when it is something else.</summary>
    /// <param name="largest">Of the longer side, in pixels.</param>
    public static unsafe BitmapSource? Load(byte[] bytes, int largest)
    {
        nint drawing = Open(bytes);
        if (drawing == 0) return null;
        nint screen = 0, bitmap = 0, before = 0;
        try
        {
            var header = new Header();
            if (GetEnhMetaFileHeader(drawing, sizeof(Header), &header) == 0) return null;
            double width = (double)header.Frame.Right - header.Frame.Left, height = (double)header.Frame.Bottom - header.Frame.Top;
            if (width <= 0 || height <= 0) return null;
            // It has no pixels, only a size. Twice as fine as on the screen looks good when it is enlarged a little.
            const double perPixel = 2540 / 96.0;
            double scale = Math.Min(2 / perPixel, largest / Math.Max(width, height));
            int columns = Math.Max(1, (int)(width * scale)), rows = Math.Max(1, (int)(height * scale));
            var format = new BitmapHeader { Size = sizeof(BitmapHeader), Width = columns, Height = -rows, Planes = 1, BitCount = 32 };
            screen = CreateCompatibleDC(0);
            bitmap = CreateDIBSection(screen, &format, 0, out nint pixels, 0, 0);
            if (screen == 0 || bitmap == 0) return null;
            before = SelectObject(screen, bitmap);
            new Span<byte>((void*)pixels, columns * rows * 4).Fill(0xFF);
            var place = new Rect { Right = columns, Bottom = rows };
            if (!PlayEnhMetaFile(screen, drawing, &place)) return null;
            GdiFlush();
            var result = BitmapSource.Create(columns, rows, 96, 96, PixelFormats.Bgr32, null, pixels, columns * rows * 4, columns * 4);
            result.Freeze();
            return result;
        }
        finally
        {
            if (before != 0) SelectObject(screen, before);
            if (bitmap != 0) DeleteObject(bitmap);
            if (screen != 0) DeleteDC(screen);
            DeleteEnhMetaFile(drawing);
        }
    }

    private static unsafe nint Open(byte[] bytes)
    {
        const uint placeable = 0x9AC6CDD7, emf = 0x464D4520;
        if (bytes.Length >= 88 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 1 && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)) == emf) return SetEnhMetaFileBits(bytes.Length, bytes);
        ReadOnlySpan<byte> content = bytes;
        var size = new MetafilePicture { Mode = 8 }; // both directions have their own scale
        if (bytes.Length > 40 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == placeable)
        {
            short At(int offset) => BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(offset));
            double unit = 2540.0 / Math.Max((ushort)1, (ushort)At(14)); // so many of its own units are an inch
            (size.Width, size.Height) = ((int)(Math.Abs(At(10) - At(6)) * unit), (int)(Math.Abs(At(12) - At(8)) * unit));
            content = content[22..];
        }
        // The plain kind begins with its type, the length of its header in words and the version.
        if (content.Length < 18 || content[0] is not (1 or 2) || content[1] != 0 || content[2] != 9 || content[3] != 0) return 0;
        // Without a size, Windows would stretch it to the shape of the screen. It gets the shape of its window instead, and 20 cm on
        // the longer side, which is drawn sharp enough. Windows ignores a shape that is given without a size.
        if ((size.Width <= 0 || size.Height <= 0) && Window(content) is var (width, height))
        {
            double unit = 20_000.0 / Math.Max(width, height);
            (size.Width, size.Height) = (Math.Max(1, (int)(width * unit)), Math.Max(1, (int)(height * unit)));
        }
        fixed (byte* start = content) return SetWinMetaFileBits(content.Length, start, 0, size.Width > 0 && size.Height > 0 ? &size : null);
    }

    /// <summary>The size of the window that a plain WMF drawing sets for itself, in its own units.</summary>
    private static (int Width, int Height)? Window(ReadOnlySpan<byte> wmf)
    {
        const ushort setWindowExtent = 0x020C, end = 0;
        // Each record has its length in words and what it does, followed by what it needs.
        for (int at = 18; at + 10 <= wmf.Length;)
        {
            uint words = BinaryPrimitives.ReadUInt32LittleEndian(wmf[at..]);
            ushort function = BinaryPrimitives.ReadUInt16LittleEndian(wmf[(at + 4)..]);
            if (function == setWindowExtent)
            {
                int height = Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(wmf[(at + 6)..])), width = Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(wmf[(at + 8)..]));
                return width > 0 && height > 0 ? (width, height) : null;
            }
            if (function == end || words < 3 || words > (wmf.Length - at) / 2) return null;
            at += (int)words * 2;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Header
    {
        public int Type, Size;
        public Rect Bounds, Frame;
        public fixed int More[17];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MetafilePicture { public int Mode, Width, Height; public nint Handle; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader { public int Size, Width, Height; public short Planes, BitCount; public int Compression, ImageSize, HorizontalResolution, VerticalResolution, ColorsUsed, ColorsImportant; }

    [DllImport("gdi32.dll")] private static extern nint SetEnhMetaFileBits(int size, byte[] bytes);
    [DllImport("gdi32.dll")] private static extern unsafe nint SetWinMetaFileBits(int size, byte* bytes, nint device, MetafilePicture* picture);
    [DllImport("gdi32.dll")] private static extern unsafe uint GetEnhMetaFileHeader(nint drawing, int size, Header* header);
    [DllImport("gdi32.dll")] private static extern unsafe bool PlayEnhMetaFile(nint device, nint drawing, Rect* place);
    [DllImport("gdi32.dll")] private static extern bool DeleteEnhMetaFile(nint drawing);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint device);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint device);
    [DllImport("gdi32.dll")] private static extern unsafe nint CreateDIBSection(nint device, BitmapHeader* format, int usage, out nint pixels, nint section, int offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint device, nint item);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint item);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
