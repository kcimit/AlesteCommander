using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AlesteCommander.Native;

namespace AlesteCommander.Controls;

/// <summary>An open PDF file with the sizes of its pages, which decide where each one stands.</summary>
internal sealed record PdfPages(PdfFile File, IReadOnlyList<Size> Sizes)
{
    /// <exception cref="IOException">The file cannot be read, is no PDF or has a password.</exception>
    public static PdfPages Open(string path, CancellationToken ct)
    {
        var file = new PdfFile(path, ct);
        try
        {
            var sizes = new Size[file.PageCount];
            for (int i = 0; i < sizes.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (width, height) = file.PageSize(i);
                sizes[i] = new Size(Math.Max(1, width), Math.Max(1, height));
            }
            return sizes.Length > 0 ? new PdfPages(file, sizes) : throw new IOException("This PDF file has no pages.");
        }
        catch { file.Dispose(); throw; }
    }
}

/// <summary>The pages of a PDF file, one below the other. Only those in the window and next to it are drawn, in the background.</summary>
internal sealed class PdfView : ScrollViewer
{
    private readonly Sheet _sheet;

    public PdfView()
    {
        Content = _sheet = new Sheet();
        CanContentScroll = true;
        Focusable = true;
        // Always there: whether it is needed depends on the zoom, and the zoom on the room that it leaves.
        VerticalScrollBarVisibility = ScrollBarVisibility.Visible;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        SetResourceReference(BackgroundProperty, "Ac.ListBack");
        Resources[SystemColors.ControlBrushKey] = Brushes.Transparent; // the corner between the scroll bars
        _sheet.Changed += () => Changed?.Invoke();
    }

    /// <summary>Another page is in the window, or another size of it.</summary>
    public event Action? Changed;

    public int PageCount => _sheet.Pages?.Sizes.Count ?? 0;
    /// <summary>The page that takes the middle of the window, from 0.</summary>
    public int CurrentPage => _sheet.PageAt(_sheet.Offset.Y + _sheet.ViewportHeight / 2);
    /// <summary>1 for the size that the page has on paper.</summary>
    public double Zoom => _sheet.Zoom;
    /// <summary>True when all pages in the window are drawn, and not only their white paper.</summary>
    internal bool IsDrawn => _sheet.IsDrawn;

    public void Show(PdfPages pages) => _sheet.Show(pages);
    public void Clear() => _sheet.Show(null);
    public void GoToPage(int page) => _sheet.GoToPage(Math.Clamp(page, 0, Math.Max(0, PageCount - 1)));
    public void ScrollBy(double distance) => _sheet.SetVerticalOffset(_sheet.Offset.Y + distance);
    /// <summary>A little of the page before stays in the window, to read on from.</summary>
    public void ScrollPage(int direction) => ScrollBy(direction * Math.Max(40, _sheet.ViewportHeight - 40));
    public void ScrollToEdge(bool end) => _sheet.SetVerticalOffset(end ? double.MaxValue : 0);
    public void ZoomBy(double factor) => _sheet.ZoomTo(_sheet.Zoom * factor);
    public void ZoomTo(double zoom) => _sheet.ZoomTo(zoom);
    /// <summary>Changes between the whole page and the whole width.</summary>
    public void Fit() => _sheet.Fit(_sheet.Fitting == Fitting.Page ? Fitting.Width : Fitting.Page);

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        // The usual step of three lines is the same for a wheel and for a touchpad, which sends many small ones.
        if (Keyboard.Modifiers == ModifierKeys.Control) _sheet.ZoomTo(_sheet.Zoom * Math.Pow(1.15, e.Delta / 120.0), e.GetPosition(_sheet));
        else if (Keyboard.Modifiers == ModifierKeys.Shift) _sheet.SetHorizontalOffset(_sheet.Offset.X - e.Delta);
        else ScrollBy(-e.Delta);
        e.Handled = true;
    }

    private enum Fitting { None, Width, Page }

    /// <summary>The paper in the window. It is only as large as the window and moves the pages itself: as one long element, they would tremble far down.</summary>
    private sealed class Sheet : FrameworkElement, IScrollInfo
    {
        private const double Gap = 12, Smallest = 0.1, Largest = 8;
        /// <summary>Of one page. A drawing in A0 would otherwise take gigabytes; when it is enlarged, only the part in the window is drawn finely.</summary>
        private const double MostPixels = 6_000_000;

        private readonly Dictionary<int, Drawn> _drawn = [];
        private (int Page, Int32Rect Place, int FullWidth, BitmapSource? Image)? _detail;
        private double[] _tops = [];
        private double _widest, _total;
        private Size _usual, _viewport;
        private Point? _dragFrom;
        private Job? _job;
        private CancellationTokenSource? _drawing;

        /// <param name="Problem">Why there is no image.</param>
        private sealed record Drawn(int Width, int Height, BitmapSource? Image, string? Problem);
        /// <param name="Part">In pixels of the page at the given size. Null for all of it.</param>
        private sealed record Job(int Page, int Width, int Height, Int32Rect? Part);

        public Sheet()
        {
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
            ClipToBounds = true;
            MouseLeftButtonDown += (_, e) => { _dragFrom = Offset + (Vector)e.GetPosition(this); CaptureMouse(); };
            MouseMove += (_, e) => { if (_dragFrom is { } from) MoveTo(from - (Vector)e.GetPosition(this)); };
            MouseLeftButtonUp += (_, _) => ReleaseMouseCapture();
            LostMouseCapture += (_, _) => _dragFrom = null;
        }

        public event Action? Changed;

        public PdfPages? Pages { get; private set; }
        public Point Offset { get; private set; }
        public double Zoom { get; private set; } = 1;
        public Fitting Fitting { get; private set; } = Fitting.Width;
        public bool IsDrawn => Pages is not null && Next(ahead: false) is null;

        public void Show(PdfPages? pages)
        {
            _drawing?.Cancel();
            if (Pages is { } old) Task.Run(old.File.Dispose); // it waits until nothing is drawn any more
            Pages = pages;
            _drawn.Clear();
            _detail = null;
            Offset = default;
            _tops = new double[pages?.Sizes.Count ?? 0];
            (_total, _widest) = (0, 0);
            for (int i = 0; i < _tops.Length; i++)
            {
                _tops[i] = _total;
                _total += pages!.Sizes[i].Height;
                _widest = Math.Max(_widest, pages.Sizes[i].Width);
            }
            // One large drawing among many pages should not make all others tiny.
            if (pages is not null) _usual = pages.Sizes.OrderBy(s => s.Width).ElementAt(pages.Sizes.Count / 2);
            Fitting = Fitting.Width;
            Refit();
            Update();
        }

        // ---------------------------------------------------------------- places

        private double PageLeft(int page) => Math.Max((ExtentWidth - Pages!.Sizes[page].Width * Zoom) / 2, Gap);
        private double PageTop(int page) => _tops[page] * Zoom + Gap * (page + 1);

        /// <summary>The page at this height of the whole file. Between two pages, the lower one.</summary>
        public int PageAt(double y)
        {
            int low = 0, high = Math.Max(0, _tops.Length - 1);
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (PageTop(middle) + Pages!.Sizes[middle].Height * Zoom > y) high = middle; else low = middle + 1;
            }
            return low;
        }

        private (int First, int Last) Visible => (PageAt(Offset.Y), PageAt(Offset.Y + Math.Max(0, _viewport.Height - 1)));

        public void GoToPage(int page)
        {
            if (Pages is not null) MoveTo(new Point(Offset.X, PageTop(page) - Gap));
        }

        private void MoveTo(Point offset)
        {
            offset = new Point(Math.Clamp(offset.X, 0, Math.Max(0, ExtentWidth - ViewportWidth)), Math.Clamp(offset.Y, 0, Math.Max(0, ExtentHeight - ViewportHeight)));
            if (offset == Offset) return;
            Offset = offset;
            Update();
        }

        // ---------------------------------------------------------------- size

        /// <summary>The place below the given point stays where it is.</summary>
        public void ZoomTo(double zoom, Point? at = null)
        {
            Fitting = Fitting.None;
            SetZoom(zoom, at ?? new Point(ViewportWidth / 2, ViewportHeight / 2));
        }

        public void Fit(Fitting fitting)
        {
            int page = PageAt(Offset.Y + ViewportHeight / 2);
            Fitting = fitting;
            Refit();
            if (fitting == Fitting.Page) GoToPage(page);
        }

        private void Refit()
        {
            if (Pages is null || _viewport.Width <= 0 || Fitting == Fitting.None) return;
            // In a wide window, the letters would be as large as on a poster.
            const double enough = 1.5;
            double zoom = (_viewport.Width - 2 * Gap) / (_widest < _usual.Width * 1.1 ? _widest : _usual.Width);
            if (Fitting == Fitting.Page) zoom = Math.Min(zoom, (_viewport.Height - 2 * Gap) / _usual.Height);
            SetZoom(Math.Min(zoom, enough), default);
            MoveTo(Offset with { X = (ExtentWidth - ViewportWidth) / 2 }); // some pages can still be wider
        }

        private void SetZoom(double zoom, Point at)
        {
            zoom = Math.Clamp(zoom, Smallest, Largest);
            if (Pages is null || zoom == Zoom) return;
            int page = PageAt(Offset.Y + at.Y);
            double x = (Offset.X + at.X - PageLeft(page)) / Zoom, y = Offset.Y + at.Y - PageTop(page);
            if (y > 0) y *= zoom / Zoom; // the distance between the pages stays the same
            Zoom = zoom;
            Offset = new Point(-1, -1); // so that everything is drawn, even when the place stays
            MoveTo(new Point(PageLeft(page) + x * zoom - at.X, PageTop(page) + y - at.Y));
        }

        protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 0 : available.Width, double.IsInfinity(available.Height) ? 0 : available.Height);

        protected override Size ArrangeOverride(Size size)
        {
            if (size != _viewport)
            {
                _viewport = size;
                Refit();
                MoveTo(Offset);
                Update();
            }
            return size;
        }

        // ---------------------------------------------------------------- drawing

        private void Update()
        {
            ScrollOwner?.InvalidateScrollInfo();
            InvalidateVisual();
            // What is drawn at the moment may have left the window. It could take seconds.
            if (_job is { } job && Pages is not null && Visible is var (first, last) && (job.Page < first - 1 || job.Page > last + 1)) _drawing?.Cancel();
            _ = DrawAsync();
            Changed?.Invoke();
        }

        protected override void OnRender(DrawingContext context)
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // it takes the mouse everywhere
            if (Pages is null || _viewport.Height <= 0) return;
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var (first, last) = Visible;
            for (int page = first; page <= last; page++)
            {
                // Exactly on the pixels of the screen. Otherwise, all letters become blurred.
                Size full = PixelSize(page);
                var paper = new Rect(Math.Round((PageLeft(page) - Offset.X) * dpi) / dpi, Math.Round((PageTop(page) - Offset.Y) * dpi) / dpi, full.Width / dpi, full.Height / dpi);
                context.DrawRectangle(Brushes.White, null, paper);
                if (!_drawn.TryGetValue(page, out Drawn? drawn)) continue;
                if (drawn.Image is not null) context.DrawImage(drawn.Image, paper);
                else context.DrawText(new FormattedText(drawn.Problem, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 14, Brushes.Black, dpi) { MaxTextWidth = Math.Max(20, paper.Width - 40) }, paper.TopLeft + new Vector(20, 20));
                if (_detail is var (its, place, width, image) && its == page && width == (int)full.Width && image is not null)
                    context.DrawImage(image, new Rect(paper.X + place.X / dpi, paper.Y + place.Y / dpi, place.Width / dpi, place.Height / dpi));
            }
        }

        /// <summary>Of a page at the present zoom, in pixels of the screen.</summary>
        private Size PixelSize(int page)
        {
            double scale = Zoom * VisualTreeHelper.GetDpi(this).DpiScaleX;
            Size size = Pages!.Sizes[page];
            return new Size(Math.Max(1, Math.Round(size.Width * scale)), Math.Max(1, Math.Round(size.Height * scale)));
        }

        /// <summary>What is missing most: first the pages in the window, then their finer parts, and then the neighbors.</summary>
        private Job? Next(bool ahead)
        {
            if (Pages is null || _viewport.Height <= 0) return null;
            var (first, last) = Visible;
            for (int page = first; page <= last; page++) if (Missing(page) is { } job) return job;
            for (int page = first; page <= last; page++) if (MissingDetail(page) is { } job) return job;
            if (!ahead) return null;
            return last + 1 < Pages.Sizes.Count && Missing(last + 1) is { } next ? next : first > 0 ? Missing(first - 1) : null;

            Job? Missing(int page)
            {
                Size size = PixelSize(page);
                double less = Math.Min(1, Math.Sqrt(MostPixels / (size.Width * size.Height)));
                int width = Math.Max(1, (int)(size.Width * less)), height = Math.Max(1, (int)(size.Height * less));
                return _drawn.TryGetValue(page, out Drawn? drawn) && (drawn.Image is null || drawn.Width == width && drawn.Height == height) ? null : new Job(page, width, height, null);
            }

            Job? MissingDetail(int page)
            {
                Size size = PixelSize(page);
                if (size.Width * size.Height <= MostPixels || _drawn.GetValueOrDefault(page)?.Image is null) return null;
                double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                var window = new Rect((Offset.X - PageLeft(page)) * dpi, (Offset.Y - PageTop(page)) * dpi, _viewport.Width * dpi, _viewport.Height * dpi);
                window.Intersect(new Rect(size));
                if (window.IsEmpty || window.Width < 1 || window.Height < 1) return null;
                if (_detail is var (its, place, full, _) && its == page && full == (int)size.Width && place.X <= window.X && place.Y <= window.Y && place.X + place.Width >= window.Right - 1 && place.Y + place.Height >= window.Bottom - 1) return null;
                // Another half around it, so that a small step does not need a new one.
                window.Inflate(window.Width / 4, window.Height / 4);
                window.Intersect(new Rect(size));
                return new Job(page, (int)size.Width, (int)size.Height, new Int32Rect((int)window.X, (int)window.Y, (int)window.Width, (int)window.Height));
            }
        }

        /// <summary>One after the other, and always what is needed most at that moment. While somebody scrolls on, the pages between are left out.</summary>
        private async Task DrawAsync()
        {
            if (_job is not null) return;
            try
            {
                while (Pages is { } pages && Next(ahead: true) is { } job)
                {
                    _job = job;
                    using var cancel = _drawing = new CancellationTokenSource();
                    BitmapSource? image = null;
                    string? problem = null;
                    try { image = await Task.Run(() => Draw(pages, job, cancel.Token)); }
                    catch (OperationCanceledException) { continue; }
                    catch (Exception e) when (e is IOException or COMException or NotSupportedException or InvalidOperationException or ArgumentException or OutOfMemoryException) { problem = e.Message; }
                    if (Pages != pages) continue;
                    if (job.Part is { } part) _detail = (job.Page, part, job.Width, image);
                    else _drawn[job.Page] = new Drawn(job.Width, job.Height, image, problem);
                    var (first, last) = Visible;
                    foreach (int far in _drawn.Keys.Where(p => p < first - 1 || p > last + 1).ToList()) _drawn.Remove(far);
                    if (_detail is { } detail && (detail.Page < first || detail.Page > last)) _detail = null;
                    InvalidateVisual();
                }
            }
            finally { (_job, _drawing) = (null, null); }
        }

        private static BitmapSource Draw(PdfPages pages, Job job, CancellationToken ct)
        {
            if (job.Part is not { } part) return pages.File.Draw(job.Page, job.Width, job.Height, ct);
            Size size = pages.Sizes[job.Page];
            double x = size.Width / job.Width, y = size.Height / job.Height;
            return pages.File.Draw(job.Page, part.Width, part.Height, ct, new Rect(part.X * x, part.Y * y, part.Width * x, part.Height * y));
        }

        // ---------------------------------------------------------------- what the scroll bars ask for

        public ScrollViewer? ScrollOwner { get; set; }
        public bool CanHorizontallyScroll { get; set; }
        public bool CanVerticallyScroll { get; set; }
        public double ExtentWidth => Pages is null ? 0 : Math.Max(_viewport.Width, _widest * Zoom + 2 * Gap);
        public double ExtentHeight => Pages is null ? 0 : _total * Zoom + Gap * (_tops.Length + 1);
        public double ViewportWidth => _viewport.Width;
        public double ViewportHeight => _viewport.Height;
        public double HorizontalOffset => Offset.X;
        public double VerticalOffset => Offset.Y;
        public void SetHorizontalOffset(double offset) => MoveTo(Offset with { X = offset });
        public void SetVerticalOffset(double offset) => MoveTo(Offset with { Y = offset });
        public void LineUp() => SetVerticalOffset(Offset.Y - 48);
        public void LineDown() => SetVerticalOffset(Offset.Y + 48);
        public void LineLeft() => SetHorizontalOffset(Offset.X - 48);
        public void LineRight() => SetHorizontalOffset(Offset.X + 48);
        public void PageUp() => SetVerticalOffset(Offset.Y - ViewportHeight);
        public void PageDown() => SetVerticalOffset(Offset.Y + ViewportHeight);
        public void PageLeft() => SetHorizontalOffset(Offset.X - ViewportWidth);
        public void PageRight() => SetHorizontalOffset(Offset.X + ViewportWidth);
        public void MouseWheelUp() => LineUp();
        public void MouseWheelDown() => LineDown();
        public void MouseWheelLeft() => LineLeft();
        public void MouseWheelRight() => LineRight();
        public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;
    }
}
