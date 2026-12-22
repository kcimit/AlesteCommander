using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;

namespace AlesteCommander.Controls;

/// <summary>Text, binary, hex, image, PDF and formatted view with the single key commands of the Double Commander viewer.</summary>
public sealed class ViewerControl : Grid, IDisposable
{
    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "png", "gif", "bmp", "tif", "tiff", "ico", "webp", "heic", "avif", "jxr", "wdp",
    };

    private readonly ByteView _bytes = new();
    private readonly ScrollBar _bar = new() { Style = (Style)Application.Current.FindResource("Ac.ScrollBar") };
    private readonly ScrollViewer _imageScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed, Focusable = true };
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly MarkdownView _page = new() { Visibility = Visibility.Collapsed };
    private readonly PdfView _pdf = new() { Visibility = Visibility.Collapsed };
    /// <summary>What the formatted view shows was made from this. Without the blocks, which can be large.</summary>
    private (Encoding? Encoding, long Length, string? Note) _pageFile;
    /// <summary>The files that links have led away from, and how far they were scrolled.</summary>
    private readonly Stack<(string Path, double Offset)> _before = [];
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TextBlock _status = new() { Margin = new Thickness(6, 3, 6, 3), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
    private CancellationTokenSource? _loading;
    /// <summary>Images that are probably shown next, each with the state of its file before it was read.</summary>
    private readonly Dictionary<string, Task<((long, long) State, (BitmapSource?, bool) Image)>> _ahead = [];
    private bool _fit = true, _updating, _isPreview;
    /// <summary>Point of the image that was grabbed with the mouse.</summary>
    private Point? _dragFrom;
    private readonly DockPanel _findBar = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(6, 4, 6, 2) };
    private readonly TextBox _find = Ui.Edit(width: 260);
    private readonly CheckBox _matchCase = Ui.Check("Match case");
    private readonly TextBlock _findNote = Ui.Text("", 12.5, dim: true, wrap: false);
    private readonly Button _findButton;
    private CancellationTokenSource? _finding;
    /// <summary>The state of _loading while a link is followed.</summary>
    private CancellationTokenSource? _following;
    private string _path = "";
    private string _note = "";

    public ViewerControl()
    {
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        this.SetResourceReference(BackgroundProperty, "Ac.Window");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Ac.WindowText");
        _imageScroll.SetResourceReference(BackgroundProperty, "Ac.ListBack");
        _imageScroll.Resources[SystemColors.ControlBrushKey] = Brushes.Transparent; // the corner between the scroll bars
        _image.LayoutTransform = _scale;
        _imageScroll.Content = _image;
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        SetColumn(_bar, 1);
        SetColumnSpan(_imageScroll, 2);
        SetColumnSpan(_page, 2);
        SetColumnSpan(_pdf, 2);
        StackPanel find = Ui.Row(Ui.Text("Find", wrap: false).Margin(0, 0, 6, 0), _find, Ui.IconButton(0xE70E, "Previous (Shift+F3)", () => _ = FindAsync(true)).Margin(4, 0, 0, 0),
            Ui.IconButton(0xE70D, "Next (F3 or Enter)", () => _ = FindAsync(false)), _matchCase.Margin(8, 0, 12, 0), _findNote);
        Button close = Ui.IconButton(0xE711, "Close (Esc)", CloseFind);
        DockPanel.SetDock(close, Dock.Right);
        _findBar.Children.Add(close);
        _findBar.Children.Add(find);
        foreach (UIElement child in find.Children) if (child is FrameworkElement element) element.VerticalAlignment = VerticalAlignment.Center;
        _findBar.PreviewKeyDown += (_, e) => e.Handled = HandleFindKey(e.Key, Keyboard.Modifiers);
        _find.TextChanged += (_, _) => _findNote.Text = "";
        SetRow(_findBar, 1);
        SetColumnSpan(_findBar, 2);
        _findButton = Ui.IconButton(0xE721, "Find", OpenFind, 13);
        DockPanel.SetDock(_findButton, Dock.Right);
        var line = new DockPanel();
        line.Children.Add(_findButton);
        line.Children.Add(_status);
        SetRow(line, 2);
        SetColumnSpan(line, 2);
        Children.Add(_bytes);
        Children.Add(_bar);
        Children.Add(_imageScroll);
        Children.Add(_page);
        Children.Add(_pdf);
        Children.Add(_findBar);
        Children.Add(line);

        _bytes.Changed += UpdateBar;
        _bar.ValueChanged += (_, e) => { if (!_updating) _bytes.Top = (long)e.NewValue; };
        _imageScroll.SizeChanged += (_, _) => { if (_fit) Fit(); };
        _imageScroll.PreviewMouseWheel += (_, e) => { Zoom(e.Delta > 0 ? 1.15 : 1 / 1.15, e.GetPosition(_imageScroll)); e.Handled = true; };
        _image.MouseLeftButtonDown += (_, e) =>
        {
            _dragFrom = e.GetPosition(_imageScroll) + new Vector(_imageScroll.HorizontalOffset, _imageScroll.VerticalOffset);
            _image.CaptureMouse();
        };
        _image.MouseMove += (_, e) =>
        {
            if (_dragFrom is not { } from) return;
            Vector offset = from - e.GetPosition(_imageScroll);
            _imageScroll.ScrollToHorizontalOffset(offset.X);
            _imageScroll.ScrollToVerticalOffset(offset.Y);
        };
        _image.MouseLeftButtonUp += (_, _) => _image.ReleaseMouseCapture();
        _image.LostMouseCapture += (_, _) => _dragFrom = null;
        _page.Scrolled += () => { if (IsFormatted) UpdateStatus(); };
        _page.LinkClicked += target => _ = FollowAsync(target);
        _pdf.Changed += () => { if (IsPdf) UpdateStatus(); };
        Unloaded += (_, _) => Dispose();
    }

    public bool IsImage => _imageScroll.Visibility == Visibility.Visible;
    /// <summary>True for a Markdown file or a Word document that is shown with headings, lists and so on.</summary>
    public bool IsFormatted => _page.Visibility == Visibility.Visible;
    /// <summary>True for a PDF file whose pages are shown.</summary>
    public bool IsPdf => _pdf.Visibility == Visibility.Visible;
    public ViewerPart Part => IsImage ? ViewerPart.Image : IsPdf ? ViewerPart.Pdf : !IsFormatted ? ViewerPart.Text : _pageFile.Encoding is null ? ViewerPart.Word : ViewerPart.Markdown;
    /// <summary>A link has led here from another file.</summary>
    public bool CanGoBack => _before.Count > 0;
    public string Path => _path;
    internal double ImageScale => _scale.ScaleX;
    /// <summary>Tells the keys in the status line and the hints. In the quick view, they belong to the panels.</summary>
    public bool OwnsKeys
    {
        get;
        init { field = value; _findButton.ToolTip = value ? "Find (F7 or Ctrl+F)" : "Find"; }
    }

    internal MarkdownView Page => _page;
    internal PdfView Pdf => _pdf;
    internal string Status => _status.Text;
    /// <summary>Opens the browser or the mail program. Tests replace it.</summary>
    internal Action<string> OpenAddress { private get; set; } = address => Shell.Open(address, directory: "");

    /// <summary>A link has led to another file.</summary>
    public event Action<string>? Followed;

    /// <summary>The search field was closed. Without anybody who listens, the keys go to the text again.</summary>
    public event Action? FindClosed;

    public static bool IsImageFile(string path) => ImageTypes.Contains(System.IO.Path.GetExtension(path).TrimStart('.')) || RawImage.IsRaw(path);
    public static bool IsMarkdown(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" or ".mdown" or ".mkd";
    public static bool IsWord(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".docm" or ".dotx" or ".dotm";

    public void Dispose()
    {
        _loading?.Cancel();
        _finding?.Cancel();
        _ahead.Clear();
        _bytes.Close();
        _page.Clear();
        _pdf.Clear();
    }

    /// <summary>Loads images in the background that will probably be shown next, and forgets the others.</summary>
    public void LoadAhead(IReadOnlyList<string> paths)
    {
        foreach (string old in _ahead.Keys.Except(paths).ToList()) _ahead.Remove(old);
        foreach (string path in paths)
            if (path != _path && !_ahead.ContainsKey(path)) _ahead[path] = Task.Run(() => (State(path), LoadImage(path)));
    }

    private Task<(BitmapSource? Image, bool IsPreview)> TakeImageAsync(string path)
    {
        if (!_ahead.Remove(path, out var ahead)) return Task.Run(() => LoadImage(path));
        return Task.Run(async () =>
        {
            var (state, image) = await ahead;
            return state == State(path) ? image : LoadImage(path); // it may have been edited since
        });
    }

    private static (long, long) State(string path) => NativeFind.Get(path) is { } file ? (file.Length, file.ModifiedUtcTicks) : default;

    public void FocusContent()
    {
        if (IsImage) _imageScroll.Focus(); else if (IsFormatted) _page.Focus(); else if (IsPdf) _pdf.Focus(); else _bytes.Focus();
    }

    public Task OpenAsync(string path)
    {
        _before.Clear();
        return ShowAsync(path);
    }

    /// <param name="forceBytes">Shows the characters of the file, whatever it is.</param>
    /// <param name="encoding">For a formatted text. Null: finds it out.</param>
    private async Task ShowAsync(string path, bool forceBytes = false, Encoding? encoding = null)
    {
        _loading?.Cancel();
        _finding?.Cancel();
        var cancel = _loading = new CancellationTokenSource();
        _path = path;
        _note = "";
        try
        {
            if (!forceBytes && IsImageFile(path))
            {
                var (bitmap, isPreview) = await TakeImageAsync(path);
                if (cancel.IsCancellationRequested) return;
                if (bitmap is not null)
                {
                    _bytes.Close();
                    _isPreview = isPreview;
                    SetImage(bitmap);
                    ShowPart(_imageScroll);
                    Fit();
                    return;
                }
            }
            if (!forceBytes && (IsMarkdown(path) || IsWord(path)))
            {
                string problem = "too large to be formatted";
                MarkdownPage? page = null;
                try { page = await Task.Run(() => IsWord(path) ? MarkdownView.ReadDocx(path, cancel.Token) : MarkdownView.Read(path, encoding, cancel.Token), cancel.Token); }
                catch (InvalidDataException e) { problem = e.Message; }
                if (cancel.IsCancellationRequested) return;
                if (page is not null)
                {
                    _bytes.Close();
                    _pageFile = (page.Encoding, page.Length, page.Note);
                    _page.Show(page);
                    ShowPart(_page);
                    UpdateStatus();
                    return;
                }
                _note = problem + "    ";
            }
            if (!forceBytes && System.IO.Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    PdfPages pages = await Task.Run(() => PdfPages.Open(path, cancel.Token), cancel.Token);
                    if (cancel.IsCancellationRequested) { _ = Task.Run(pages.File.Dispose); return; }
                    _bytes.Close();
                    ShowPart(_pdf);
                    _pdf.Show(pages);
                    UpdateStatus();
                    return;
                }
                catch (IOException e) { _note = e.Message + "    "; }
                if (cancel.IsCancellationRequested) return;
            }
            ShowPart(_bytes);
            _bytes.Open(path);
            UpdateStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (cancel.IsCancellationRequested) return;
            ShowPart(_bytes);
            _bytes.Close();
            _status.Text = e.Message;
        }
    }

    public void Clear(string note)
    {
        _loading?.Cancel();
        _finding?.Cancel();
        _bytes.Close();
        _bytes.InvalidateVisual();
        ShowPart(_bytes);
        _status.Text = note;
    }

    private void ShowPart(UIElement part)
    {
        foreach (UIElement each in new UIElement[] { _bytes, _imageScroll, _page, _pdf }) each.Visibility = each == part ? Visibility.Visible : Visibility.Collapsed;
        _bar.Visibility = _bytes.Visibility;
        _findButton.Visibility = IsPicture ? Visibility.Collapsed : Visibility.Visible;
        if (IsPicture) _findBar.Visibility = Visibility.Collapsed;
        _findNote.Text = "";
        if (part != _imageScroll) _image.Source = null;
        if (part != _page) _page.Clear();
        if (part != _pdf) _pdf.Clear();
    }

    /// <summary>There is no text to search in. Windows only draws the pages of a PDF file.</summary>
    private bool IsPicture => IsImage || IsPdf;

    // ---------------------------------------------------------------- links

    private async Task FollowAsync(string target)
    {
        // The second click of a double click. Until the next file is shown, the links of the one before are still there.
        if (_following is not null && _following == _loading) return;
        CancellationTokenSource current = _following = _loading!;
        try
        {
            if (Uri.TryCreate(target, UriKind.Absolute, out Uri? address) && address.Scheme is "http" or "https" or "mailto") { OpenAddress(address.AbsoluteUri); return; }
            // Files are only shown and never started: a text could name any program.
            string? path = MarkdownView.LocalFile(target, _path);
            bool exists = path is not null && await Task.Run(() => File.Exists(PathUtil.Extended(path)));
            if (current.IsCancellationRequested) return; // meanwhile, another file was opened
            if (!exists) { _status.Text = $"Not found: {path ?? target}"; return; }
            _before.Push((_path, _page.Offset));
            Task shown = ShowAsync(path!);
            current = _following = _loading!;
            await shown;
            if (current.IsCancellationRequested) return;
            if (target.IndexOf('#') is >= 0 and var at && IsFormatted) _page.GoToAnchor(Uri.UnescapeDataString(target[(at + 1)..]));
            Followed?.Invoke(_path);
            FocusContent();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) { _status.Text = e.Message; }
        finally { if (_following == current) _following = null; }
    }

    /// <summary>Returns to the file with the link that was followed last. False when there is none.</summary>
    public bool GoBack()
    {
        if (!_before.TryPop(out var before)) return false;
        _ = BackAsync();
        return true;

        async Task BackAsync()
        {
            Task shown = ShowAsync(before.Path);
            CancellationTokenSource current = _loading!;
            await shown;
            if (current.IsCancellationRequested) return;
            Followed?.Invoke(_path);
            FocusContent();
            _page.UpdateLayout();
            _page.GoTo(before.Offset);
        }
    }

    /// <summary>The image, or null when it cannot be shown. IsPreview: it is the one that the camera has put into a raw file.</summary>
    internal static (BitmapSource? Image, bool IsPreview) LoadImage(string path)
    {
        try
        {
            if (!RawImage.IsRaw(path)) return (LoadFile(path), false);
            const int goodSize = 1000;
            RawPreview? preview = RawImage.ReadPreview(path);
            if (preview is not null && Math.Max(preview.Width, preview.Height) >= goodSize && Decode(new MemoryStream(preview.Jpeg), preview.Orientation) is { } good) return (good, true);
            // Windows reads the sensor data when its Raw Image Extension is installed.
            if (LoadFile(path) is { } developed && developed.PixelWidth > (preview?.Width ?? 0)) return (developed, false);
            return (preview is null ? null : Decode(new MemoryStream(preview.Jpeg), preview.Orientation), true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, false); }
    }

    private static BitmapSource? LoadFile(string path, int largerThan = 0)
    {
        using var stream = new FileStream(PathUtil.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Decode(stream, null, largerThan);
    }

    /// <param name="turned">Orientation, when it is known from elsewhere.</param>
    /// <param name="largerThan">Smaller images are not of interest.</param>
    /// <param name="mostPixels">Larger ones are refused before they are decoded: a small file can unpack to gigabytes.</param>
    internal static BitmapSource? Decode(Stream stream, ushort? turned, int largerThan = 0, long mostPixels = long.MaxValue)
    {
        try
        {
            // With OnLoad, WPF reads all metadata first and refuses images of some cameras because of their notes in it.
            BitmapFrame frame = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            if (Math.Max(frame.PixelWidth, frame.PixelHeight) <= largerThan || (long)frame.PixelWidth * frame.PixelHeight > mostPixels) return null;
            ushort orientation = turned ?? 1;
            try { if (turned is null && frame.Metadata is BitmapMetadata meta && meta.GetQuery("System.Photo.Orientation") is ushort value) orientation = value; }
            catch (Exception e) when (e is NotSupportedException or ArgumentException or InvalidOperationException or IOException) { }
            // Decoded completely here: the stream is closed afterwards, and turning an image while it is decoded takes ten times as long.
            BitmapSource result = new CachedBitmap(frame, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            double angle = orientation switch { 3 or 4 => 180, 6 or 7 => 90, 5 or 8 => 270, _ => 0 }; // after mirroring
            bool mirrored = orientation is 2 or 4 or 5 or 7;
            if (angle != 0 || mirrored)
            {
                var transform = new TransformGroup();
                if (mirrored) transform.Children.Add(new ScaleTransform(-1, 1));
                transform.Children.Add(new RotateTransform(angle));
                result = new TransformedBitmap(result, transform);
            }
            result.Freeze();
            return result;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException or ArgumentException or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private void SetImage(BitmapSource bitmap)
    {
        _image.Source = bitmap;
        // One image pixel per device pixel at 100 %.
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        (_image.Width, _image.Height) = (bitmap.PixelWidth / dpi, bitmap.PixelHeight / dpi);
        _note = $"{bitmap.PixelWidth} × {bitmap.PixelHeight}" + (_isPreview ? "    picture of the camera" : "");
    }

    /// <summary>
    /// The picture of the camera can be much smaller than what the sensor has recorded. Developing that takes seconds,
    /// so it starts only when somebody looks closely.
    /// </summary>
    private async Task DevelopAsync()
    {
        if (!_isPreview || _fit || _scale.ScaleX < 1 || _image.Source is not BitmapSource preview) return;
        _isPreview = false;
        string path = _path, note = _note;
        var current = _loading;
        _note += "    loading all details …";
        UpdateStatus();
        BitmapSource? developed = null;
        try { developed = await Task.Run(() => LoadFile(path, largerThan: Math.Max(preview.PixelWidth, preview.PixelHeight) * 11 / 10)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (_image.Source != preview || _loading != current) return;
        _note = note;
        if (developed is not null)
        {
            // The same part stays in the middle, in the same size, or pixel by pixel when that was asked for.
            double x = Middle(_imageScroll.HorizontalOffset, _imageScroll.ViewportWidth, _imageScroll.ExtentWidth), y = Middle(_imageScroll.VerticalOffset, _imageScroll.ViewportHeight, _imageScroll.ExtentHeight);
            double shown = _image.Width * _scale.ScaleX;
            SetImage(developed);
            if (_fit) Fit();
            else if (_scale.ScaleX != 1) _scale.ScaleX = _scale.ScaleY = shown / _image.Width;
            _imageScroll.UpdateLayout();
            _imageScroll.ScrollToHorizontalOffset(x * _imageScroll.ExtentWidth - _imageScroll.ViewportWidth / 2);
            _imageScroll.ScrollToVerticalOffset(y * _imageScroll.ExtentHeight - _imageScroll.ViewportHeight / 2);
        }
        UpdateStatus();

        static double Middle(double offset, double viewport, double extent) => extent <= viewport ? 0.5 : (offset + viewport / 2) / extent;
    }

    private void Fit()
    {
        if (_image.Source is null || _imageScroll.ActualWidth <= 0) return;
        double factor = Math.Min(_imageScroll.ActualWidth / _image.Width, _imageScroll.ActualHeight / _image.Height);
        _scale.ScaleX = _scale.ScaleY = Math.Min(1, factor * 0.998);
        _fit = true;
        UpdateStatus();
    }

    /// <summary>The part of the image below the given point stays where it is.</summary>
    private void Zoom(double factor, Point? at = null)
    {
        Point fixedPoint = at ?? new Point(_imageScroll.ViewportWidth / 2, _imageScroll.ViewportHeight / 2);
        Point inImage = _imageScroll.TranslatePoint(fixedPoint, _image);
        _fit = false;
        _scale.ScaleX = _scale.ScaleY = Math.Clamp(_scale.ScaleX * factor, 0.02, 32);
        _imageScroll.UpdateLayout();
        Vector moved = _image.TranslatePoint(inImage, _imageScroll) - fixedPoint;
        _imageScroll.ScrollToHorizontalOffset(_imageScroll.HorizontalOffset + moved.X);
        _imageScroll.ScrollToVerticalOffset(_imageScroll.VerticalOffset + moved.Y);
        UpdateStatus();
        _ = DevelopAsync();
    }

    private void UpdateBar()
    {
        _updating = true;
        _bar.Maximum = Math.Max(0, _bytes.RowCount - _bytes.VisibleRows);
        _bar.ViewportSize = _bytes.VisibleRows;
        _bar.LargeChange = _bytes.VisibleRows;
        _bar.Value = _bytes.Top;
        _updating = false;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_path.Length == 0) return;
        string name = PathUtil.FileName(_path);
        if (IsFormatted) _status.Text = $"{name}    {SizeFormat.FormatExact(_pageFile.Length)} bytes    {(_pageFile.Encoding is { } encoding ? EncodingName(encoding) : "Word document")}    {(int)_page.Percent} %{(OwnsKeys && _pageFile.Encoding is not null ? "    1: as text" : "")}{(_pageFile.Note is { } note ? "    " + note : "")}";
        else if (IsPdf) _status.Text = $"{name}    page {_pdf.CurrentPage + 1} of {_pdf.PageCount}    {_pdf.Zoom * 100:0} %{(OwnsKeys ? "    F: whole page or whole width" : "")}";
        else _status.Text = IsImage
            ? $"{name}    {_note}    {_scale.ScaleX * 100:0} %"
            : $"{name}    {_note}{SizeFormat.FormatExact(_bytes.Length)} bytes    {_bytes.Mode}    {EncodingName(_bytes.Encoding)}    {(_bytes.Wrap ? "wrap    " : "")}{(_bytes.RowCount <= 1 ? 100 : Math.Min(100, 100 * (_bytes.Top + _bytes.VisibleRows) / _bytes.RowCount))} %";
    }

    private static string EncodingName(Encoding encoding) => encoding.CodePage switch
    {
        65001 => "UTF-8", 1200 => "UTF-16LE", 1201 => "UTF-16BE",
        var page when page == TextEncoding.Ansi.CodePage => $"ANSI ({page})",
        var page when page == TextEncoding.Oem.CodePage => $"OEM ({page})",
        _ => encoding.WebName,
    };

    private async Task SetModeAsync(ByteMode mode)
    {
        if (IsPicture || IsFormatted) await ShowAsync(_path, forceBytes: true);
        _bytes.Mode = mode;
        _bytes.Focus();
    }

    // ---------------------------------------------------------------- search

    /// <summary>True for a key that was pressed in the search field. Letters are then no commands.</summary>
    public bool IsFindField(object? source) => source is DependencyObject element && _findBar.IsAncestorOf(element);

    private void OpenFind()
    {
        if (IsPicture) return;
        _findBar.Visibility = Visibility.Visible;
        _findBar.UpdateLayout(); // what is not visible yet cannot take the focus
        _find.Focus();
        _find.SelectAll();
    }

    private void CloseFind()
    {
        _finding?.Cancel();
        _findBar.Visibility = Visibility.Collapsed;
        if (FindClosed is { } closed) closed(); else FocusContent();
    }

    private bool HandleFindKey(Key key, ModifierKeys modifiers)
    {
        switch (key, modifiers)
        {
            case (Key.Enter or Key.F3, 0): _ = FindAsync(false); break;
            case (Key.Enter or Key.F3, ModifierKeys.Shift): _ = FindAsync(true); break;
            case (Key.F7, 0) or (Key.F, ModifierKeys.Control): _find.SelectAll(); break;
            case (Key.Escape, 0): CloseFind(); break;
            default: return false;
        }
        return true;
    }

    /// <summary>Goes to the next place, or to the one before. At the end it goes on from the other side.</summary>
    private async Task FindAsync(bool backward)
    {
        if (_find.Text.Length == 0 || _findBar.Visibility != Visibility.Visible) OpenFind();
        string text = _find.Text;
        if (IsPicture || text.Length == 0) return;
        _finding?.Cancel();
        var cancel = _finding = new CancellationTokenSource();
        _findNote.Text = "";
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            if (await Find(false)) return;
            bool again = await Find(true);
            if (!cancel.IsCancellationRequested) _findNote.Text = !again ? "Not found" : backward ? "Continued from the end" : "Continued from the beginning";
        }
        catch (OperationCanceledException) { }
        finally { if (_finding == cancel) Mouse.OverrideCursor = null; }

        Task<bool> Find(bool fromEdge)
        {
            bool matchCase = _matchCase.IsChecked == true;
            return IsFormatted ? Task.FromResult(_page.Find(text, matchCase, backward, fromEdge)) : _bytes.FindAsync(text, matchCase, backward, cancel.Token, fromEdge);
        }
    }

    private bool HandlePageKey(Key key, ModifierKeys modifiers)
    {
        switch (key, modifiers)
        {
            case (Key.Down or Key.Up, 0): _page.ScrollLine(key == Key.Down ? 1 : -1); break;
            case (Key.PageDown or Key.Space, 0): _page.ScrollPage(1); break;
            case (Key.PageUp, 0) or (Key.Space, ModifierKeys.Shift): _page.ScrollPage(-1); break;
            case (Key.Home or Key.End, 0 or ModifierKeys.Control): _page.ScrollToEdge(key == Key.End); break;
            case (Key.A or Key.S or Key.Z or Key.X, 0) when _pageFile.Encoding is null: break; // it says itself how it is written
            case (Key.A, 0): _ = ShowAsync(_path, encoding: TextEncoding.Ansi); break;
            case (Key.S, 0): _ = ShowAsync(_path, encoding: TextEncoding.Oem); break;
            case (Key.Z, 0): _ = ShowAsync(_path, encoding: TextEncoding.Utf8); break;
            case (Key.X, 0): _ = ShowAsync(_path, encoding: Encoding.Unicode); break;
            case (Key.W, 0): break; // always wrapped
            case (Key.Add or Key.OemPlus, _): _page.IncreaseZoom(); break;
            case (Key.Subtract or Key.OemMinus, _): _page.DecreaseZoom(); break;
            case (Key.Multiply, _) or (Key.D0 or Key.NumPad0, ModifierKeys.Control): _page.Zoom = 100; break;
            case (Key.A, ModifierKeys.Control): _page.SelectEverything(); break;
            case (Key.C, ModifierKeys.Control): if (!_page.Selection.IsEmpty) Shell.PutText(_page.Selection.Text); break;
            case (Key.G, ModifierKeys.Control):
                if (InputDialog.Show(Window.GetWindow(this), "Go to", "Percent of the text:") is { } text && double.TryParse(text.Trim(' ', '%'), out double percent)) _page.GoToPercent(percent);
                break;
            default: return false;
        }
        return true;
    }

    private bool HandlePdfKey(Key key, ModifierKeys modifiers)
    {
        switch (key, modifiers)
        {
            case (Key.Down or Key.Up, 0): _pdf.ScrollBy(key == Key.Down ? 48 : -48); break;
            case (Key.PageDown or Key.Space, 0): _pdf.ScrollPage(1); break;
            case (Key.PageUp, 0) or (Key.Space, ModifierKeys.Shift): _pdf.ScrollPage(-1); break;
            case (Key.Right or Key.Left, 0): _pdf.GoToPage(_pdf.CurrentPage + (key == Key.Right ? 1 : -1)); break;
            case (Key.Home or Key.End, 0 or ModifierKeys.Control): _pdf.ScrollToEdge(key == Key.End); break;
            case (Key.F, 0): _pdf.Fit(); break;
            case (Key.Add or Key.OemPlus, _): _pdf.ZoomBy(1.25); break;
            case (Key.Subtract or Key.OemMinus, _): _pdf.ZoomBy(0.8); break;
            case (Key.Multiply, _) or (Key.D0 or Key.NumPad0, ModifierKeys.Control): _pdf.ZoomTo(1); break;
            case (Key.G, ModifierKeys.Control):
                if (InputDialog.Show(Window.GetWindow(this), "Go to", $"Page, from 1 to {_pdf.PageCount}:") is { } text && int.TryParse(text.Trim(), out int page)) _pdf.GoToPage(page - 1);
                break;
            default: return false;
        }
        return true;
    }

    /// <summary>Returns true when the key was used.</summary>
    public bool HandleKey(Key key, ModifierKeys modifiers)
    {
        if (IsFormatted && HandlePageKey(key, modifiers) || IsPdf && HandlePdfKey(key, modifiers)) return true;
        switch (key, modifiers)
        {
            case (Key.D1 or Key.NumPad1, 0): _ = SetModeAsync(ByteMode.Text); break;
            case (Key.D2 or Key.NumPad2, 0): _ = SetModeAsync(ByteMode.Binary); break;
            case (Key.D3 or Key.NumPad3, 0): _ = SetModeAsync(ByteMode.Hex); break;
            case (Key.D6 or Key.NumPad6, 0): _ = ShowAsync(_path); break;
            case (Key.A, 0): _bytes.Encoding = TextEncoding.Ansi; break;
            case (Key.S, 0): _bytes.Encoding = TextEncoding.Oem; break;
            case (Key.Z, 0): _bytes.Encoding = TextEncoding.Utf8; break;
            case (Key.X, 0): _bytes.Encoding = Encoding.Unicode; break;
            case (Key.W, 0): _bytes.Wrap = !_bytes.Wrap; break;
            case (Key.F, 0) when IsImage: Fit(); break;
            case (Key.Add or Key.OemPlus, _) when IsImage: Zoom(1.25); break;
            case (Key.Subtract or Key.OemMinus, _) when IsImage: Zoom(0.8); break;
            case (Key.Multiply, _) when IsImage: _fit = false; _scale.ScaleX = _scale.ScaleY = 1; _ = DevelopAsync(); break;
            case (Key.F2, 0): _ = ShowAsync(_path); break;
            case (Key.F7, 0) or (Key.F, ModifierKeys.Control): OpenFind(); break;
            case (Key.F3, 0): _ = FindAsync(false); break;
            case (Key.F3, ModifierKeys.Shift): _ = FindAsync(true); break;
            case (Key.A, ModifierKeys.Control): _bytes.SelectAll(); break;
            case (Key.C, ModifierKeys.Control):
                if (IsImage && _image.Source is BitmapSource bitmap) Clipboard.SetImage(bitmap);
                else if (_bytes.HasSelection) Shell.PutText(_bytes.SelectedText());
                break;
            case (Key.G, ModifierKeys.Control):
                if (InputDialog.Show(Window.GetWindow(this), "Go to", "Row number, or percent such as 50%:") is { } text)
                {
                    if (text.TrimEnd().EndsWith('%') && double.TryParse(text.TrimEnd(' ', '%'), out double percent)) _bytes.GoToOffset((long)(_bytes.Length * percent / 100));
                    else if (long.TryParse(text, out long row)) _bytes.Top = row - 1;
                }
                break;
            default: return false;
        }
        UpdateStatus();
        return true;
    }
}
