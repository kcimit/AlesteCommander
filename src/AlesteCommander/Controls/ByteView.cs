using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Controls;

public enum ByteMode { Text, Binary, Hex }

/// <summary>
/// Shows files of any size: only the visible part is read. The positions of text lines are collected in the background,
/// and only every 64th one is kept, so even huge logs need little memory.
/// </summary>
public sealed class ByteView : FrameworkElement, IDisposable
{
    private const int IndexStep = 64, HexBytes = 16, BinaryBytes = 100, MaxColumns = 4096, TabWidth = 8;

    private SafeFileHandle? _file;
    private CancellationTokenSource? _indexing, _detecting;
    private List<long> _index = [0];
    private long _rowCount = 1;
    private int _wrapColumns = MaxColumns;
    private long _top;
    private int _left;
    private long _selectionStart = -1, _selectionEnd = -1;
    private bool _selecting;
    private ByteMode _mode;
    private Encoding _encoding = TextEncoding.Utf8;
    private bool _wrap;
    private WheelSteps _wheel, _sideways;

    public ByteView()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
    }

    public long Length { get; private set; }
    public long RowCount => _mode == ByteMode.Text ? Interlocked.Read(ref _rowCount) : Math.Max(1, (Length + BytesPerRow - 1) / BytesPerRow);
    public long Top { get => _top; set => ScrollTo(value); }
    public int VisibleRows => Math.Max(1, (int)(ActualHeight / Painter.LineHeight));
    public bool HasSelection => _selectionStart >= 0 && _selectionStart != _selectionEnd;
    public event Action? Changed;

    private static TextPainter Painter => Theme.Current.MonoText;
    private int BytesPerRow => _mode == ByteMode.Hex ? HexBytes : BinaryBytes;

    public ByteMode Mode
    {
        get => _mode;
        set { long offset = TopOffset(); _mode = value; Reindex(offset); }
    }

    public Encoding Encoding
    {
        get => _encoding;
        set { long offset = TopOffset(); _encoding = value; Reindex(offset); }
    }

    public bool Wrap
    {
        get => _wrap;
        set { long offset = TopOffset(); _wrap = value; _left = 0; Reindex(offset); }
    }

    public void Open(string path)
    {
        Close();
        _file = File.OpenHandle(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_file);
        byte[] sample = new byte[8192];
        int read = RandomAccess.Read(_file, sample, 0);
        _encoding = TextEncoding.Detect(_file, out bool open);
        _mode = TextEncoding.LooksBinary(sample.AsSpan(0, read)) ? ByteMode.Hex : ByteMode.Text;
        _top = 0;
        _left = 0;
        _selectionStart = _selectionEnd = -1;
        Reindex(0);
        if (open) _ = DetectBehindAsync(_file, _encoding);
    }

    /// <summary>The first special character may come late in a long file. Until it is found, every encoding shows the same.</summary>
    private async Task DetectBehindAsync(SafeFileHandle file, Encoding guess)
    {
        CancellationToken token = (_detecting = new CancellationTokenSource()).Token;
        try
        {
            Encoding found = await Task.Run(() => TextEncoding.DetectBehind(file, token), token);
            // The user may have chosen another encoding or file in the meantime.
            if (!token.IsCancellationRequested && ReferenceEquals(_file, file) && ReferenceEquals(_encoding, guess) && !ReferenceEquals(found, guess)) Encoding = found;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    public void Close()
    {
        _detecting?.Cancel();
        _detecting = null;
        _indexing?.Cancel();
        _indexing = null;
        _file?.Dispose();
        _file = null;
        Length = 0;
    }

    public void Dispose() => Close();

    private int Read(long offset, Span<byte> buffer)
    {
        if (_file is null || offset >= Length) return 0;
        try { return RandomAccess.Read(_file, buffer, offset); }
        catch (IOException) { return 0; }
        catch (ObjectDisposedException) { return 0; }
    }

    private int Preamble => _encoding.GetPreamble() is { Length: > 0 } mark && Length >= mark.Length && Starts(mark) ? mark.Length : 0;

    private bool Starts(byte[] mark)
    {
        byte[] head = new byte[mark.Length];
        return Read(0, head) == mark.Length && head.AsSpan().SequenceEqual(mark);
    }

    private static bool IsUtf16(Encoding e) => e is UnicodeEncoding;

    // ---------------------------------------------------------------- line index

    /// <summary>Collects line starts in the background and returns to the given offset as soon as it is reached.</summary>
    private void Reindex(long offset)
    {
        _indexing?.Cancel();
        _wrapColumns = _wrap ? Math.Clamp((int)((ActualWidth - 8) / Painter.CharWidth), 20, MaxColumns) : MaxColumns;
        if (_mode != ByteMode.Text || _file is null)
        {
            _top = Math.Clamp(offset / BytesPerRow, 0, Math.Max(0, RowCount - 1));
            InvalidateVisual();
            Changed?.Invoke();
            return;
        }
        var cancel = _indexing = new CancellationTokenSource();
        var index = new List<long> { Preamble };
        _index = index;
        _rowCount = 1;
        _top = 0;
        bool found = offset <= 0;
        CancellationToken token = cancel.Token;
        var scanner = new RowScanner(this, _encoding, _wrapColumns);
        Task.Run(() =>
        {
            long position = index[0], rows = 1, lastReport = 0;
            while (!token.IsCancellationRequested)
            {
                long next = scanner.Next(position);
                if (next < 0) break;
                if (!found && next > offset)
                {
                    found = true;
                    long row = rows - 1;
                    Dispatcher.BeginInvoke(() => { if (!token.IsCancellationRequested) ScrollTo(row); });
                }
                position = next;
                if (rows % IndexStep == 0) lock (index) index.Add(position);
                rows++;
                Interlocked.Exchange(ref _rowCount, rows);
                if (Environment.TickCount64 - lastReport > 100)
                {
                    lastReport = Environment.TickCount64;
                    Dispatcher.BeginInvoke(() => { if (!token.IsCancellationRequested) { InvalidateVisual(); Changed?.Invoke(); } });
                }
            }
            Dispatcher.BeginInvoke(() => { if (!token.IsCancellationRequested) { InvalidateVisual(); Changed?.Invoke(); } });
        }, token);
        InvalidateVisual();
        Changed?.Invoke();
    }

    /// <summary>Finds where the next row starts, with its own buffer so that it can run beside drawing.</summary>
    private sealed class RowScanner(ByteView view, Encoding encoding, int columns)
    {
        private readonly byte[] _buffer = new byte[1 << 16];
        private long _start = -1;
        private int _count;
        private readonly bool _wide = IsUtf16(encoding), _bigEndian = encoding.CodePage == 1201, _utf8 = encoding.CodePage == 65001;

        private int At(long offset)
        {
            if (offset < _start || offset >= _start + _count || _start < 0)
            {
                _start = offset;
                _count = view.Read(offset, _buffer);
                if (_count <= 0) { _start = -1; return -1; }
            }
            return _buffer[offset - _start];
        }

        /// <returns>Start of the row after the one at the offset, or -1 at the end of the file.</returns>
        public long Next(long offset)
        {
            int column = 0;
            while (true)
            {
                int value = At(offset);
                if (value < 0) return -1;
                int size = 1;
                if (_wide)
                {
                    int second = At(offset + 1);
                    if (second < 0) return -1;
                    value = _bigEndian ? value << 8 | second : second << 8 | value;
                    size = 2;
                }
                if (value is '\n' or '\r')
                {
                    offset += size;
                    if (value == '\r')
                    {
                        int low = At(_wide && _bigEndian ? offset + 1 : offset), high = _wide ? At(_bigEndian ? offset : offset + 1) : 0;
                        if (low == '\n' && high == 0) offset += size;
                    }
                    return offset < view.Length ? offset : -1;
                }
                bool continuation = _utf8 && (value & 0xC0) == 0x80 || _wide && value is >= 0xDC00 and < 0xE000;
                if (!continuation)
                {
                    if (column >= columns) return offset;
                    column += value == '\t' ? TabWidth - column % TabWidth : 1;
                }
                offset += size;
            }
        }
    }

    private RowScanner? _drawScanner;
    private (Encoding, int) _drawScannerKey;

    private RowScanner DrawScanner()
    {
        if (_drawScanner is null || _drawScannerKey != (_encoding, _wrapColumns))
            (_drawScanner, _drawScannerKey) = (new RowScanner(this, _encoding, _wrapColumns), (_encoding, _wrapColumns));
        return _drawScanner;
    }

    private long RowOffset(long row)
    {
        if (_mode != ByteMode.Text) return row * BytesPerRow;
        long position;
        lock (_index)
        {
            int slot = (int)Math.Min(row / IndexStep, _index.Count - 1);
            position = _index[slot];
            row -= (long)slot * IndexStep;
        }
        RowScanner scanner = DrawScanner();
        for (; row > 0; row--)
        {
            long next = scanner.Next(position);
            if (next < 0) return position;
            position = next;
        }
        return position;
    }

    private long TopOffset() => _file is null ? 0 : RowOffset(_top);

    /// <summary>Row that contains the offset. Only complete once the index has reached it.</summary>
    private long RowAt(long offset)
    {
        if (_mode != ByteMode.Text) return offset / BytesPerRow;
        long row, position;
        lock (_index)
        {
            int slot = _index.BinarySearch(offset);
            if (slot < 0) slot = Math.Max(0, ~slot - 1);
            row = (long)slot * IndexStep;
            position = _index[slot];
        }
        RowScanner scanner = DrawScanner();
        while (scanner.Next(position) is >= 0 and var next && next <= offset) { position = next; row++; }
        return row;
    }

    // ---------------------------------------------------------------- drawing

    /// <summary>Text of a row and, for every displayed character, the offset it came from.</summary>
    private (string Text, List<long> Offsets) Decode(long offset, long end)
    {
        byte[] bytes = new byte[Math.Clamp(end - offset, 0, MaxColumns * 4 + 8)];
        int count = Read(offset, bytes);
        var text = new StringBuilder();
        var offsets = new List<long>();
        if (_mode == ByteMode.Hex)
        {
            text.Append(offset.ToString("X8")).Append("  ");
            for (int i = 0; i < text.Length; i++) offsets.Add(offset);
            for (int i = 0; i < HexBytes; i++)
            {
                text.Append(i < count ? bytes[i].ToString("X2") : "  ").Append(i == 7 ? "  " : " ");
                while (offsets.Count < text.Length) offsets.Add(offset + Math.Min(i, count));
            }
            text.Append(' ');
            offsets.Add(offset + count);
        }
        if (_mode != ByteMode.Text)
        {
            Encoding single = _encoding.IsSingleByte ? _encoding : TextEncoding.Ansi;
            char[] characters = single.GetChars(bytes, 0, count);
            for (int i = 0; i < characters.Length; i++)
            {
                text.Append(char.IsControl(characters[i]) ? '.' : characters[i]);
                offsets.Add(offset + i);
            }
            offsets.Add(offset + count);
            return (text.ToString(), offsets);
        }

        // Every character is noted at its first byte, as the selection begins and ends there.
        char[] output = new char[4];
        if (_encoding.CodePage == 65001)
        {
            for (int i = 0, used; i < count; i += used)
            {
                Rune.DecodeFromUtf8(bytes.AsSpan(i, count - i), out Rune rune, out used);
                Add(output.AsSpan(0, rune.EncodeToUtf16(output)), offset + i);
            }
        }
        else
        {
            Decoder decoder = _encoding.GetDecoder();
            for (int i = 0, first = 0; i < count; i++)
            {
                int produced = decoder.GetChars(bytes, i, 1, output, 0, flush: i == count - 1);
                if (produced == 0) continue;
                Add(output.AsSpan(0, produced), offset + first);
                first = i + 1;
            }
        }
        offsets.Add(end);
        return (text.ToString(), offsets);

        void Add(ReadOnlySpan<char> characters, long at)
        {
            foreach (char c in characters)
            {
                if (c is '\r' or '\n' or '\uFEFF') continue;
                int width = c == '\t' ? TabWidth - text.Length % TabWidth : 1;
                text.Append(c == '\t' ? ' ' : char.IsControl(c) ? '·' : c, width);
                for (int w = 0; w < width; w++) offsets.Add(at);
            }
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        Theme theme = Theme.Current;
        dc.DrawRectangle(theme.Background, null, new Rect(RenderSize));
        if (_file is null) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip, height = Painter.LineHeight, width = Painter.CharWidth;
        long start = Math.Min(_selectionStart, _selectionEnd), stop = Math.Max(_selectionStart, _selectionEnd);
        var selection = (Brush)FindResource("Ac.ActivePath");
        long offset = RowOffset(_top);
        RowScanner scanner = DrawScanner();
        for (int i = 0; i <= VisibleRows && _top + i < RowCount; i++)
        {
            long end = _mode == ByteMode.Text ? scanner.Next(offset) : Math.Min(Length, offset + BytesPerRow);
            bool last = end < 0;
            if (last) end = Length;
            var (text, offsets) = Decode(offset, end);
            double y = i * height;
            if (HasSelection && stop > offset && start < end)
            {
                int from = -1, to = -1;
                for (int c = 0; c < text.Length; c++)
                    if (offsets[c] >= start && offsets[c] < stop) { if (from < 0) from = c; to = c + 1; }
                if (from >= 0) dc.DrawRectangle(selection, null, new Rect(4 + (from - _left) * width, y, (to - from) * width, height));
            }
            if (_left < text.Length)
                Painter.Draw(dc, _left > 0 ? text[_left..] : text, theme.WindowText, 4, y, Math.Max(ActualWidth, 1) + width, TextAlignment.Left, dpi);
            if (last || end >= Length) break;
            offset = end;
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (_wrap && info.WidthChanged && _mode == ByteMode.Text) Reindex(TopOffset());
        else { InvalidateVisual(); Changed?.Invoke(); }
    }

    public void ScrollTo(long row)
    {
        row = Math.Clamp(row, 0, Math.Max(0, RowCount - VisibleRows));
        if (row == _top) return;
        _top = row;
        InvalidateVisual();
        Changed?.Invoke();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Shift) ScrollSideways(-_sideways.Add(e.Delta, 8));
        else ScrollTo(_top - _wheel.Add(e.Delta, 3));
        e.Handled = true;
    }

    private void ScrollSideways(int columns)
    {
        if (_wrap) return;
        _left = Math.Clamp(_left + columns, 0, MaxColumns);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down: ScrollTo(_top + 1); break;
            case Key.Up: ScrollTo(_top - 1); break;
            case Key.PageDown or Key.Space: ScrollTo(_top + VisibleRows - 1); break;
            case Key.PageUp: ScrollTo(_top - VisibleRows + 1); break;
            case Key.Home: _left = 0; ScrollTo(0); InvalidateVisual(); break;
            case Key.End: ScrollTo(RowCount); break;
            case Key.Right when Keyboard.Modifiers == 0: ScrollSideways(8); break;
            case Key.Left when Keyboard.Modifiers == 0: ScrollSideways(-8); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---------------------------------------------------------------- selection and search

    internal long OffsetAt(Point point)
    {
        long row = Math.Clamp(_top + (long)Math.Floor(point.Y / Painter.LineHeight), 0, RowCount - 1);
        long offset = RowOffset(row);
        long end = _mode == ByteMode.Text ? DrawScanner().Next(offset) : Math.Min(Length, offset + BytesPerRow);
        if (end < 0) end = Length;
        var (_, offsets) = Decode(offset, end);
        int column = (int)Math.Round((point.X - 4) / Painter.CharWidth) + _left;
        return offsets[Math.Clamp(column, 0, offsets.Count - 1)];
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (_file is null) return;
        _selectionStart = _selectionEnd = OffsetAt(e.GetPosition(this));
        _selecting = CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_selecting) return;
        Point point = e.GetPosition(this);
        if (point.Y < 0) ScrollTo(_top - 1);
        else if (point.Y > ActualHeight) ScrollTo(_top + 1);
        _selectionEnd = OffsetAt(point);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _selecting = false;
        ReleaseMouseCapture();
    }

    public void SelectAll()
    {
        (_selectionStart, _selectionEnd) = (0, Length);
        InvalidateVisual();
    }

    /// <summary>The selected text, at most 64 MB.</summary>
    public string SelectedText()
    {
        if (!HasSelection) return "";
        long start = Math.Min(_selectionStart, _selectionEnd), stop = Math.Max(_selectionStart, _selectionEnd);
        byte[] bytes = new byte[Math.Min(stop - start, 64 << 20)];
        int count = Read(start, bytes);
        return _mode == ByteMode.Hex ? string.Join(' ', bytes.Take(count).Select(b => b.ToString("X2"))) : _encoding.GetString(bytes, 0, count).TrimStart('\uFEFF');
    }

    /// <summary>Looks for text from the selection on, forward or backward. Returns false when there is none.</summary>
    /// <param name="fromEdge">Begins at the very beginning, or backward at the end.</param>
    public async Task<bool> FindAsync(string text, bool caseSensitive, bool backward, CancellationToken ct, bool fromEdge = false)
    {
        if (text.Length == 0 || _file is null) return false;
        SafeFileHandle file = _file;
        Encoding encoding = _encoding;
        int unit = IsUtf16(encoding) ? 2 : 1;
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var selected = HasSelection ? (Offset: Math.Min(_selectionStart, _selectionEnd), Length: Math.Abs(_selectionEnd - _selectionStart)) : (-1, 0);
        // What is selected counts too: when more letters were typed, it may still be the right place. Only when it is just that, the next one is meant.
        var (found, length) = await From(fromEdge ? backward ? Length : 0 : !HasSelection ? TopOffset() : selected.Offset + (backward ? unit : 0));
        if (!fromEdge && found >= 0 && (found, length) == selected) (found, length) = await From(selected.Offset + (backward ? 0 : unit));
        if (found < 0) return false;
        (_selectionStart, _selectionEnd) = (found, found + length);
        long row = RowAt(found);
        if (row < _top || row >= _top + VisibleRows - 1) ScrollTo(row - VisibleRows / 3);
        InvalidateVisual();
        return true;

        async Task<(long Offset, long Length)> From(long start)
        {
            var place = await Task.Run(() => Search(text, comparison, encoding, start, backward, ct), ct);
            // A place in the file that was open before means nothing in this one.
            if (ct.IsCancellationRequested || !ReferenceEquals(_file, file)) throw new OperationCanceledException(ct);
            return place;
        }
    }

    /// <param name="start">Backward, only places before it count.</param>
    private (long Offset, long Length) Search(string text, StringComparison comparison, Encoding encoding, long start, bool backward, CancellationToken ct)
    {
        const int block = 1 << 20;
        int overlap = encoding.GetMaxByteCount(text.Length);
        int unit = IsUtf16(encoding) ? 2 : 1;
        byte[] buffer = new byte[block + overlap];
        long position = backward ? Math.Max(0, start - block) : start;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            position -= position % unit;
            int count = Read(position, buffer);
            if (backward) count = (int)Math.Min(count, Math.Max(0, start - position + overlap));
            if (count <= 0) return (-1, 0);
            int skip = 0;
            if (encoding.CodePage == 65001) while (skip < Math.Min(4, count) && (buffer[skip] & 0xC0) == 0x80) skip++;
            string decoded = encoding.GetString(buffer, skip, count - skip);
            int at = backward ? decoded.LastIndexOf(text, comparison) : decoded.IndexOf(text, comparison);
            while (backward && at >= 0 && position + skip + Bytes(at) >= start)
                at = at == 0 ? -1 : decoded.LastIndexOf(text, at - 1 + text.Length - 1 < 0 ? 0 : Math.Min(decoded.Length - 1, at + text.Length - 2), comparison);
            if (at >= 0)
                return (position + skip + Bytes(at), Bytes(at + text.Length) - Bytes(at));
            if (backward)
            {
                if (position == 0) return (-1, 0);
                position = Math.Max(0, position - block);
            }
            else
            {
                if (position + count >= Length) return (-1, 0);
                position += block;
            }

            // How many bytes the first characters take. Each byte that is no UTF-8 is one character, which would have three bytes if it were written again.
            int Bytes(int characters)
            {
                if (encoding.CodePage != 65001 || !decoded.AsSpan(0, characters).Contains('\uFFFD')) return encoding.GetByteCount(decoded.AsSpan(0, characters));
                int bytes = skip;
                for (int i = 0; i < characters;)
                {
                    Rune.DecodeFromUtf8(buffer.AsSpan(bytes, count - bytes), out Rune rune, out int used);
                    i += rune.Utf16SequenceLength;
                    bytes += used;
                }
                return bytes - skip;
            }
        }
    }

    public void GoToOffset(long offset) => ScrollTo(RowAt(Math.Clamp(offset, 0, Length)));
}
