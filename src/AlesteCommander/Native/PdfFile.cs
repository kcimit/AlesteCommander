using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Media.Imaging;
using AlesteCommander.Core.Files;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Native;

/// <summary>
/// A PDF file, drawn by Windows itself (Windows.Data.Pdf). The functions are called by their place in the table, because the usual reference
/// to them would add 25 MB to the program. That renderer only makes pictures and does not give the text.
/// All members may be called from any thread, but not from one that shows windows: drawing takes time.
/// </summary>
internal sealed unsafe class PdfFile : IDisposable
{
    private static readonly Guid DocumentStatics = new("433A0B5F-C007-4788-90F2-08143D922599"), RenderOptions = new("3C98056F-B7CF-4C29-9A04-52D90267F425"),
        RandomAccessStream = new("905A0FE1-BC53-11DF-8C49-001E4FC686DA"), AsyncInfo = new("00000036-0000-0000-C000-000000000046"), Closable = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E"),
        BmpEncoder = new("69BE8BB4-D66D-47C8-865A-ED1589433782");
    private const int WrongPassword = unchecked((int)0x8007052B);

    private struct Area { public float X, Y, Width, Height; }

    private readonly Lock _lock = new();
    private readonly FileContent _content;
    private nint _stream, _document;
    /// <summary>What Windows multiplies every size with, such as 1.5 for a screen at 150 %. Null while it is not known.</summary>
    private double? _scale;

    /// <exception cref="IOException">The file cannot be read, is no PDF or has a password.</exception>
    public PdfFile(string path, CancellationToken ct = default)
    {
        _content = new FileContent(path);
        try
        {
            _stream = Wrap(_content);
            nint statics = 0, operation = 0;
            try
            {
                statics = Factory("Windows.Data.Pdf.PdfDocument", DocumentStatics);
                nint created;
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Method(statics, 8))(statics, _stream, &created)); // LoadFromStreamAsync
                operation = created;
                Wait(operation, ct);
                nint document;
                Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(operation, 8))(operation, &document)); // GetResults
                _document = document;
            }
            finally { Release(operation); Release(statics); }
            uint count;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Method(_document, 7))(_document, &count));
            PageCount = (int)count;
        }
        catch (Exception e)
        {
            Dispose();
            if (e is not COMException) throw;
            throw new IOException(e.HResult == WrongPassword ? "This PDF file is protected by a password, and can only be opened in another program."
                : _content.Problem ?? $"This PDF file cannot be shown. It may be damaged (0x{e.HResult:X8}).", e);
        }
    }

    public int PageCount { get; }

    /// <summary>In units of 1/96 inch, as it is shown at 100 %. Turned pages are turned already.</summary>
    /// <exception cref="IOException">The page is damaged, or the file was closed meanwhile.</exception>
    public (double Width, double Height) PageSize(int page)
    {
        lock (_lock)
        {
            nint item = 0;
            try
            {
                item = Page(page);
                (float Width, float Height) size;
                Check(((delegate* unmanaged[Stdcall]<nint, (float, float)*, int>)Method(item, 10))(item, &size));
                return (size.Width, size.Height);
            }
            catch (COMException e) { throw new IOException(_content.Problem ?? $"Page {page + 1} cannot be shown. The file may be damaged (0x{e.HResult:X8}).", e); }
            finally { Close(item); }
        }
    }

    /// <summary>One page in exactly so many pixels.</summary>
    /// <param name="part">Only this part of the page, in the units of its size. It then fills the given width and height.</param>
    /// <exception cref="IOException">The page is damaged, or the file was closed meanwhile.</exception>
    public BitmapSource Draw(int page, int width, int height, CancellationToken ct, Rect? part = null)
    {
        byte[] bytes;
        lock (_lock)
        {
            var (fullWidth, fullHeight) = PageSize(page);
            Rect source = part ?? new Rect(0, 0, fullWidth, fullHeight);
            if (_scale is null)
            {
                const int wide = 1000; // enough to know it exactly
                _scale = Math.Max(0.1, Math.Round((double)BitConverter.ToInt32(Render(page, wide, 1, source, ct), 18) / wide, 2)); // where a BMP file has its width
            }
            // Not every number of pixels can be reached. A little more than the wanted part gets drawn, and is cut off again.
            int askedWidth = (int)Math.Ceiling(width / _scale.Value), askedHeight = (int)Math.Ceiling(height / _scale.Value);
            source.Width *= askedWidth * _scale.Value / width;
            source.Height *= askedHeight * _scale.Value / height;
            bytes = Render(page, askedWidth, askedHeight, source, ct);
        }
        BitmapSource image = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        if (image.PixelWidth > width || image.PixelHeight > height) image = new CroppedBitmap(image, new Int32Rect(0, 0, Math.Min(width, image.PixelWidth), Math.Min(height, image.PixelHeight)));
        image.Freeze();
        return image;
    }

    /// <summary>The contents of a BMP file.</summary>
    private byte[] Render(int page, int width, int height, Rect source, CancellationToken ct)
    {
        lock (_lock)
        {
            nint item = 0, options = 0, memory = 0, target = 0, action = 0;
            try
            {
                item = Page(page);
                options = Activate("Windows.Data.Pdf.PdfPageRenderOptions", RenderOptions);
                Check(((delegate* unmanaged[Stdcall]<nint, Area, int>)Method(options, 7))(options, new Area { X = (float)source.X, Y = (float)source.Y, Width = (float)source.Width, Height = (float)source.Height }));
                Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Method(options, 9))(options, (uint)width));
                Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Method(options, 11))(options, (uint)height));
                Check(((delegate* unmanaged[Stdcall]<nint, Guid, int>)Method(options, 17))(options, BmpEncoder)); // packing it as PNG would only take time
                memory = SHCreateMemStream(0, 0);
                if (memory == 0) throw new OutOfMemoryException();
                target = Wrap(memory);
                nint created;
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)Method(item, 7))(item, target, options, &created));
                action = created;
                Wait(action, ct);
                Check(((delegate* unmanaged[Stdcall]<nint, int>)Method(action, 8))(action));
                return Bytes(memory);
            }
            catch (COMException e) { throw new IOException(_content.Problem ?? $"Page {page + 1} cannot be shown (0x{e.HResult:X8}).", e); }
            finally
            {
                foreach (nint used in (ReadOnlySpan<nint>)[action, target, memory, options]) Release(used);
                Close(item);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            Release(_document);
            Close(_stream);
            (_document, _stream) = (0, 0);
            _content.Dispose();
        }
    }

    private nint Page(int index)
    {
        if (_document == 0) throw new IOException("The file was closed.");
        nint page;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Method(_document, 6))(_document, (uint)index, &page));
        return page;
    }

    // ---------------------------------------------------------------- calls

    /// <summary>Every object begins with the address of the table of its functions. The first six are the same in all of them.</summary>
    private static void* Method(nint item, int index) => (*(void***)item)[index];

    private static void Check(int result) { if (result < 0) throw new COMException(null, result); }

    private static void Release(nint item) { if (item != 0) Marshal.Release(item); }

    /// <summary>Frees what an object holds at once, and not when the last one that knows it goes.</summary>
    private static void Close(nint item)
    {
        if (item == 0) return;
        if (Marshal.QueryInterface(item, in Closable, out nint closable) >= 0)
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, int>)Method(closable, 6))(closable);
            Release(closable);
        }
        Release(item);
    }

    /// <summary>Being called at the end would need another table of functions. Asking now and then is much simpler, and there is a thread that has time.</summary>
    private static void Wait(nint operation, CancellationToken ct)
    {
        Check(Marshal.QueryInterface(operation, in AsyncInfo, out nint info));
        try
        {
            const int started = 0, completed = 1;
            int status, error;
            var waiter = new SpinWait();
            while (true)
            {
                Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Method(info, 7))(info, &status));
                if (status != started) break;
                if (ct.IsCancellationRequested)
                {
                    _ = ((delegate* unmanaged[Stdcall]<nint, int>)Method(info, 9))(info);
                    ct.ThrowIfCancellationRequested();
                }
                waiter.SpinOnce();
            }
            if (status == completed) return;
            Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Method(info, 8))(info, &error));
            throw new COMException(null, error < 0 ? error : unchecked((int)0x80004004)); // cancelled
        }
        finally { Release(info); }
    }

    private static nint Factory(string type, Guid kind) => WithName(type, name => { Check(RoGetActivationFactory(name, in kind, out nint factory)); return factory; });

    private static nint Activate(string type, Guid kind) => WithName(type, name =>
    {
        Check(RoActivateInstance(name, out nint instance));
        try { Check(Marshal.QueryInterface(instance, in kind, out nint wanted)); return wanted; }
        finally { Release(instance); }
    });

    private static nint WithName(string type, Func<nint, nint> call)
    {
        Check(WindowsCreateString(type, type.Length, out nint name));
        try { return call(name); }
        finally { _ = WindowsDeleteString(name); }
    }

    private static nint Wrap(IStream stream)
    {
        nint item = Marshal.GetComInterfaceForObject<IStream, IStream>(stream);
        try { return Wrap(item); }
        finally { Release(item); }
    }

    private static nint Wrap(nint stream)
    {
        Check(CreateRandomAccessStreamOverStream(stream, 0, in RandomAccessStream, out nint wrapped));
        return wrapped;
    }

    private static byte[] Bytes(nint memory)
    {
        var stream = (IStream)Marshal.GetUniqueObjectForIUnknown(memory);
        try
        {
            stream.Stat(out STATSTG stat, 1); // without the name
            stream.Seek(0, 0, 0);
            byte[] bytes = new byte[stat.cbSize];
            stream.Read(bytes, bytes.Length, 0);
            return bytes;
        }
        finally { Marshal.ReleaseComObject(stream); }
    }

    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint type, in Guid kind, out nint factory);
    [DllImport("combase.dll")] private static extern int RoActivateInstance(nint type, out nint instance);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string text, int length, out nint handle);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint handle);
    [DllImport("shcore.dll")] private static extern int CreateRandomAccessStreamOverStream(nint stream, int options, in Guid kind, out nint wrapped);
    [DllImport("shlwapi.dll")] private static extern nint SHCreateMemStream(nint content, uint length);

    /// <summary>The file for Windows. Opening it here allows long paths, and does not keep others from changing or deleting it.</summary>
    [ComVisible(true)]
    private sealed class FileContent : IStream, IDisposable
    {
        private readonly SafeFileHandle _file;
        private readonly long _length;
        private long _position;

        public FileContent(string path)
        {
            _file = File.OpenHandle(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
            _length = RandomAccess.GetLength(_file);
        }

        private FileContent(FileContent other) => (_file, _length, _position) = (other._file, other._length, other._position);

        /// <summary>Why reading has failed, such as a network connection that is gone. Windows would only say that the file is damaged.</summary>
        public string? Problem { get; private set; }

        public void Dispose() => _file.Dispose();

        public void Read(byte[] buffer, int count, nint countRead)
        {
            int read = 0;
            try { read = RandomAccess.Read(_file, buffer.AsSpan(0, count), _position); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = e.Message; throw; }
            _position += read;
            if (countRead != 0) Marshal.WriteInt32(countRead, read);
        }

        public void Seek(long offset, int origin, nint newPosition)
        {
            _position = Math.Max(0, origin switch { 1 => _position + offset, 2 => _length + offset, _ => offset });
            if (newPosition != 0) Marshal.WriteInt64(newPosition, _position);
        }

        public void Stat(out STATSTG stat, int flags) => stat = new STATSTG { cbSize = _length, type = 2 }; // a stream
        public void Clone(out IStream copy) => copy = new FileContent(this);
        public void Commit(int flags) { }
        public void Revert() { }
        public void CopyTo(IStream target, long count, nint read, nint written) => throw new NotImplementedException();
        public void Write(byte[] buffer, int count, nint written) => throw new NotSupportedException();
        public void SetSize(long size) => throw new NotSupportedException();
        public void LockRegion(long offset, long count, int type) => throw new NotSupportedException();
        public void UnlockRegion(long offset, long count, int type) => throw new NotSupportedException();
    }
}
