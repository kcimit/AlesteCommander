using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Settings;
using AlesteCommander.Native;

namespace AlesteCommander.Controls;

/// <summary>Horizontal positions of the five columns. The name takes whatever the others leave.</summary>
public readonly record struct ColumnLayout(double Name, double Extension, double Size, double Date, double Attributes, double Width)
{
    public static ColumnLayout For(double width, ColumnSettings columns)
    {
        double fixedWidth = columns.Extension + columns.Size + columns.Date + columns.Attributes;
        double name = Math.Max(140, width - fixedWidth);
        return new ColumnLayout(0, name, name + columns.Extension, name + columns.Extension + columns.Size,
            name + columns.Extension + columns.Size + columns.Date, Math.Max(width, name + fixedWidth));
    }
}

/// <summary>
/// The file list. Every visible row is its own drawing that is only redrawn when its content changes;
/// scrolling just moves the rows, so it stays fluid no matter how many files there are.
/// </summary>
public sealed class FileListView : FrameworkElement
{
    private const double FlashMilliseconds = 1200;

    private sealed class Row : DrawingVisual
    {
        public int Index = -1;
        public RowState State;
    }

    private readonly record struct RowState(FileItem? Item, bool Cursor, bool Active, bool Selected, long Size, object? Color, object? Icon, int Flash, int Version);

    private readonly VisualCollection _visuals;
    private readonly List<Row> _rows = [];
    private IReadOnlyList<FileItem> _items = [];
    private int _cursor;
    private int _version;
    private bool _isActive;
    private double _offset, _target;
    private bool _animating;
    private TimeSpan _lastFrame;
    private string? _message;

    private Point? _pressed;
    private int _pressedIndex = -1;
    private int _anchor;

    public FileListView()
    {
        _visuals = new VisualCollection(this);
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        AllowDrop = true;
        Loaded += (_, _) =>
        {
            Theme.Changed -= OnThemeChanged; // moving the panel may raise Loaded twice
            IconCache.Changed -= Refresh;
            Theme.Changed += OnThemeChanged;
            IconCache.Changed += Refresh;
        };
        Unloaded += (_, _) => { Theme.Changed -= OnThemeChanged; IconCache.Changed -= Refresh; StopAnimation(); };
    }

    public event Action? CursorMoved;
    public event Action? ScrollChanged;
    public event Action<FileItem>? Activated;
    public event Action? SelectionChanged;
    public event Action<Point>? ContextRequested;

    /// <summary>How visible a drive is that is not available.</summary>
    internal const double Away = 0.35;
    public event Action? DragRequested;
    /// <summary>Any mouse press, also on empty space, for activating the panel.</summary>
    public event Action? Pressed;

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    private static double RowHeight => Theme.Current.RowHeight;
    private double Dpi => VisualTreeHelper.GetDpi(this).PixelsPerDip;
    private double MaxOffset => Math.Max(0, _items.Count * RowHeight - ActualHeight);

    public double Offset => _offset;
    public double Extent => _items.Count * RowHeight;
    public int PageRows => Math.Max(1, (int)(ActualHeight / RowHeight));
    public int Count => _items.Count;

    public bool IsActive
    {
        get => _isActive;
        set { if (_isActive != value) { _isActive = value; Refresh(); } }
    }

    /// <summary>Shown instead of rows, for example while a slow directory loads.</summary>
    public string? Message
    {
        get => _message;
        set { if (_message != value) { _message = value; InvalidateVisual(); } }
    }

    public FileItem? Current => _cursor >= 0 && _cursor < _items.Count ? _items[_cursor] : null;

    public new int Cursor
    {
        get => _cursor;
        set => MoveCursor(value);
    }

    /// <summary>False when the user has scrolled away from the cursor.</summary>
    public bool IsCursorVisible => ActualHeight <= 0 || (_cursor * RowHeight >= _target - 0.5 && (_cursor + 1) * RowHeight <= _target + ActualHeight + 0.5);

    /// <summary>Replaces the rows and puts the cursor and scroll position where the caller wants them.</summary>
    /// <param name="stay">Leaves the list where it is, also when the cursor is not visible there.</param>
    public void SetItems(IReadOnlyList<FileItem> items, int cursor, double offset, bool stay = false)
    {
        _items = items;
        _cursor = Math.Clamp(cursor, 0, Math.Max(0, items.Count - 1));
        _anchor = _cursor;
        if (stay) (_offset, _target) = (Math.Min(_offset, MaxOffset), Math.Min(_target, MaxOffset)); // scrolling may be going on
        else
        {
            _offset = _target = Math.Clamp(offset, 0, MaxOffset);
            EnsureVisible(_cursor);
        }
        Refresh();
        CursorMoved?.Invoke();
        ScrollChanged?.Invoke();
    }

    public void MoveCursor(int index, bool animate = false)
    {
        index = Math.Clamp(index, 0, Math.Max(0, _items.Count - 1));
        bool moved = index != _cursor;
        _cursor = index;
        _anchor = index;
        EnsureVisible(index, animate);
        Refresh();
        if (moved) CursorMoved?.Invoke();
    }

    private void EnsureVisible(int index, bool animate = false)
    {
        if (ActualHeight <= 0) return;
        double top = index * RowHeight, bottom = top + RowHeight;
        double target = _target;
        if (top < target) target = top;
        else if (bottom > target + ActualHeight) target = bottom - ActualHeight;
        if (target != _target) ScrollTo(target, animate);
    }

    public void ScrollTo(double offset, bool animate)
    {
        _target = Math.Clamp(offset, 0, MaxOffset);
        if (animate && Theme.Current.Settings.Behavior.SmoothScrolling) { StartAnimation(); return; }
        _offset = _target;
        Refresh();
        ScrollChanged?.Invoke();
    }

    private void OnThemeChanged()
    {
        _version++;
        InvalidateVisual();
        ScrollTo(_offset, false);
    }

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 400 : available.Width, double.IsInfinity(available.Height) ? 300 : available.Height);

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (info.WidthChanged) _version++;
        _offset = _target = Math.Min(_target, MaxOffset);
        if (info.PreviousSize.Height == 0) EnsureVisible(_cursor);
        Refresh();
        ScrollChanged?.Invoke();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _version++;
        Refresh();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Theme.Current.Background, null, new Rect(RenderSize));
        if (_message is not null)
            Theme.Current.ListText.Draw(dc, _message, Brushes.Gray, 16, ActualHeight / 3, ActualWidth - 32, TextAlignment.Left, Dpi);
    }

    /// <summary>Brings the row drawings in line with the data. Cheap when nothing changed.</summary>
    public void Refresh()
    {
        if (ActualHeight <= 0 || ActualWidth <= 0) return;
        double height = RowHeight, dpi = Dpi;
        int visible = (int)Math.Ceiling(ActualHeight / height) + 1;
        while (_rows.Count < visible) { var row = new Row(); _rows.Add(row); _visuals.Add(row); }
        while (_rows.Count > visible) { _visuals.Remove(_rows[^1]); _rows.RemoveAt(_rows.Count - 1); }

        double offset = Math.Round(_offset * dpi) / dpi;
        int first = (int)(offset / height);
        long now = Environment.TickCount64;
        bool flashing = false;
        for (int i = first; i < first + visible; i++)
        {
            Row row = _rows[i % visible];
            row.Offset = new Vector(0, i * height - offset);
            FileItem? item = i < _items.Count ? _items[i] : null;
            int flash = 0;
            if (item is { FlashStart: > 0 })
            {
                double age = now - item.FlashStart;
                if (age < FlashMilliseconds) { flash = (int)(12 * (1 - age / FlashMilliseconds)) + 1; flashing = true; }
                else item.FlashStart = 0;
            }
            var state = new RowState(item, item is not null && i == _cursor, _isActive, item?.IsSelected ?? false, item?.CalculatedSize ?? 0,
                item?.HighlightCache, item is null ? null : IconCache.Get(item), flash, _version);
            if (row.Index == i && row.State == state) continue;
            row.Index = i;
            row.State = state;
            Draw(row, i, dpi);
        }
        if (flashing) StartAnimation();
    }

    private void Draw(Row row, int index, double dpi)
    {
        Theme theme = Theme.Current;
        using DrawingContext dc = row.RenderOpen();
        RowState state = row.State;
        if (state.Item is not { } item) return;

        double height = theme.RowHeight;
        var bounds = new Rect(0, 0, ActualWidth, height);
        dc.DrawRectangle((index & 1) == 0 ? theme.Background : theme.Background2, null, bounds);
        if (state is { Cursor: true, Active: true }) dc.DrawRectangle(theme.Cursor, null, bounds);
        else if (state.Cursor)
        {
            // Only a frame, so that nobody takes this panel for the active one, from which F5 copies.
            double line = Math.Max(1, Math.Round(dpi)) / dpi;
            foreach (Rect side in new[] { new Rect(0, 0, bounds.Width, line), new Rect(0, height - line, bounds.Width, line), new Rect(0, 0, line, height), new Rect(Math.Max(0, bounds.Width - line), 0, line, height) })
                dc.DrawRectangle(theme.InactiveCursor, null, side);
        }
        if (state.Flash > 0)
        {
            dc.PushOpacity(state.Flash / 13.0 * 0.45);
            dc.DrawRectangle((Brush?)state.Color ?? theme.Foreground, null, bounds);
            dc.Pop();
        }

        Brush brush = state.Selected ? theme.Mark
            : state is { Cursor: true, Active: true } ? theme.CursorText
            : (Brush?)state.Color ?? theme.Foreground;
        ColumnLayout layout = ColumnLayout.For(ActualWidth, theme.Settings.Columns);
        double y = (height - theme.ListText.LineHeight) / 2;

        double icon = theme.IconSize;
        if (state.Icon is ImageSource image)
        {
            bool isFaded = item.IsHidden || item.IsAway;
            if (isFaded) dc.PushOpacity(item.IsAway ? Away : 0.55);
            dc.DrawImage(image, new Rect(3, Math.Round((height - icon) / 2 * dpi) / dpi, icon, icon));
            if (isFaded) dc.Pop();
        }
        double textStart = icon + 7;
        const double gap = 6;
        // Directories have no extension, so a long name may use that column as well.
        double nameEnd = item.Extension.Length == 0 ? layout.Size : layout.Extension;
        double nameWidth = nameEnd - textStart - gap;
        theme.ListText.Draw(dc, theme.ListText.FitPath(item.BaseName, nameWidth), brush, textStart, y, nameWidth, TextAlignment.Left, dpi);
        theme.ListText.Draw(dc, item.Extension, brush, layout.Extension, y, layout.Size - layout.Extension - gap, TextAlignment.Left, dpi);
        theme.ListText.Draw(dc, theme.Settings.Behavior.SizeText(item), brush, layout.Size, y, layout.Date - layout.Size - gap, TextAlignment.Right, dpi);
        theme.ListText.Draw(dc, theme.Settings.Behavior.DateText(item), brush, layout.Date, y, layout.Attributes - layout.Date - gap, TextAlignment.Right, dpi);

        double flagWidth = (layout.Width - layout.Attributes) / 2;
        if (item.IsReadOnly) theme.ListText.Draw(dc, "r", brush, layout.Attributes + 2, y, flagWidth, TextAlignment.Left, dpi);
        if (item.IsHidden) theme.ListText.Draw(dc, "h", brush, layout.Attributes + 2 + flagWidth * 0.8, y, flagWidth, TextAlignment.Left, dpi);
    }

    /// <summary>Area of the name of a row, for placing the rename editor.</summary>
    public Rect NameBounds(int index)
    {
        double left = Theme.Current.IconSize + 4;
        return new Rect(left, index * RowHeight - _offset, ColumnLayout.For(ActualWidth, Theme.Current.Settings.Columns).Size - left, RowHeight);
    }

    private void StartAnimation()
    {
        if (_animating) return;
        _animating = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    private void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        TimeSpan time = ((RenderingEventArgs)e).RenderingTime;
        if (time == _lastFrame) return; // WPF may raise the event several times per frame
        double seconds = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min(0.1, (time - _lastFrame).TotalSeconds);
        _lastFrame = time;

        double distance = _target - _offset;
        if (distance != 0)
        {
            _offset = Math.Abs(distance) < 0.5 ? _target : _offset + distance * (1 - Math.Exp(-seconds * 18));
            ScrollChanged?.Invoke();
        }
        StopAnimation();
        Refresh(); // starts the animation again while rows are glowing
        if (_offset != _target && !_animating)
        {
            StartAnimation();
            _lastFrame = time;
        }
        else if (_animating) _lastFrame = time;
    }

    private int IndexAt(Point point)
    {
        int index = (int)((point.Y + _offset) / RowHeight);
        return point.Y >= 0 && index < _items.Count ? index : -1;
    }

    public FileItem? ItemAt(Point point) => IndexAt(point) is >= 0 and var index ? _items[index] : null;

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        double lines = SystemParameters.WheelScrollLines < 0 ? PageRows : SystemParameters.WheelScrollLines;
        ScrollTo(_target - e.Delta / 120.0 * lines * RowHeight, animate: true);
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Pressed?.Invoke();
        Focus();
        int index = IndexAt(e.GetPosition(this));
        if (index < 0) return;

        if (e.ChangedButton == MouseButton.Right)
        {
            int anchor = _anchor;
            MoveCursor(index);
            _anchor = anchor;
            return;
        }
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2)
        {
            _pressed = null;
            Activated?.Invoke(_items[index]);
            e.Handled = true;
            return;
        }
        ModifierKeys modifiers = Keyboard.Modifiers;
        Press(index, modifiers);
        if (modifiers.HasFlag(ModifierKeys.Shift)) return;
        _pressed = e.GetPosition(this);
        _pressedIndex = index;
    }

    /// <summary>
    /// The left button goes down on a row. As in Double Commander, all marks go when the row has none and neither Ctrl nor Shift is held.
    /// On a marked row they stay, because this may be the start of dragging all of them.
    /// </summary>
    internal void Press(int index, ModifierKeys modifiers)
    {
        FileItem item = _items[index];
        int anchor = _anchor;
        bool shift = modifiers.HasFlag(ModifierKeys.Shift), changed = true;
        if (shift)
        {
            for (int i = Math.Min(anchor, index); i <= Math.Max(anchor, index); i++) if (!_items[i].IsParent) _items[i].IsSelected = true;
        }
        else if (modifiers.HasFlag(ModifierKeys.Control))
        {
            if (!item.IsParent) item.IsSelected = !item.IsSelected;
        }
        else if (!item.IsSelected && _items.Any(i => i.IsSelected))
        {
            foreach (FileItem marked in _items) marked.IsSelected = false;
        }
        else changed = false;
        MoveCursor(index);
        if (shift) _anchor = anchor;
        if (changed) SelectionChanged?.Invoke();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pressed is not { } start || e.LeftButton != MouseButtonState.Pressed) { _pressed = null; return; }
        Vector moved = e.GetPosition(this) - start;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _pressed = null;
        if (_pressedIndex >= 0 && _pressedIndex < _items.Count && !_items[_pressedIndex].IsParent) DragRequested?.Invoke();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        _pressed = null;
        if (e.ChangedButton == MouseButton.Right) ContextRequested?.Invoke(e.GetPosition(this));
    }
}
