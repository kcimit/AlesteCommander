using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Core.Compare;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Controls;

/// <summary>Draws the visible rows of both files side by side, and at the right edge a map of all differences.</summary>
public sealed class CompareView : FrameworkElement
{
    private const double MapWidth = 14, Gap = 6, Margin_ = 4;
    private const int MaxColumns = 32768;

    // Transparent, so that they suit every background color of the settings.
    private static readonly Brush Changed = Brush(0x38, 0x40, 0x90, 0xFF), OnlyLeft = Brush(0x48, 0xFF, 0x50, 0x40), OnlyRight = Brush(0x40, 0x30, 0xC8, 0x50),
        Detail = Brush(0x80, 0xE0, 0x90, 0x20), Missing = Brush(0x18, 0xFF, 0xFF, 0xFF), MapChanged = Brush(0xFF, 0x50, 0x98, 0xF0), MapLeft = Brush(0xFF, 0xE0, 0x58, 0x48), MapRight = Brush(0xFF, 0x40, 0xB8, 0x58),
        Viewport = Brush(0x30, 0xFF, 0xFF, 0xFF);
    internal static readonly Brush Found = Brush(0xC0, 0xB0, 0x90, 0x00);

    private readonly CompareViewModel _model;
    private readonly ScrollBar _bar;
    private int _top, _left;
    private bool _updating, _onMap;
    private WheelSteps _wheel, _sideways;

    public CompareView(CompareViewModel model, ScrollBar bar)
    {
        (_model, _bar) = (model, bar);
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(model.Content) or nameof(model.Current) or nameof(model.Found))) return;
            if (e.PropertyName == nameof(model.Content)) ScrollTo(_top);
            if (e.PropertyName == nameof(model.Found) && model.Found is { } hit) RevealColumn(hit);
            Refresh();
        };
        model.RowRequested += Reveal;
        bar.ValueChanged += (_, e) => { if (!_updating) ScrollTo((int)e.NewValue); };
        Theme.Changed += Refresh;
        Unloaded += (_, _) => Theme.Changed -= Refresh;
    }

    private static SolidColorBrush Brush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static TextPainter Painter => Theme.Current.MonoText;
    private int VisibleRows => Math.Max(1, (int)(ActualHeight / Painter.LineHeight));
    private int RowCount => _model.Content?.RowCount ?? 0;
    internal int Top => _top;

    private void Refresh()
    {
        _updating = true;
        _bar.Maximum = Math.Max(0, RowCount - VisibleRows);
        _bar.ViewportSize = _bar.LargeChange = VisibleRows;
        _bar.Value = _top;
        _updating = false;
        InvalidateVisual();
    }

    private void ScrollTo(int row)
    {
        _top = Math.Clamp(row, 0, Math.Max(0, RowCount - VisibleRows));
        Refresh();
    }

    /// <summary>Scrolls only when the row is not comfortably visible.</summary>
    private void Reveal(int row)
    {
        if (row < _top + 2 || row > _top + VisibleRows - 4) ScrollTo(row - VisibleRows / 3);
    }

    private double LabelWidth(Comparison content) => (content is BinaryComparison ? 8 : Math.Max(3, content.RowCount.ToString().Length)) * Painter.CharWidth + 2 * Margin_;
    private double SideWidth => Math.Max(0, (ActualWidth - MapWidth - Gap) / 2);

    /// <summary>Goes sideways only when neither side shows a place where the text is.</summary>
    private void RevealColumn(CompareHit hit)
    {
        int columns = (int)((SideWidth - LabelWidth(_model.Content!) - Margin_) / Painter.CharWidth);
        var places = hit.Left.Concat(hit.Right).ToList();
        if (columns > 0 && !places.Exists(p => p.Start >= _left && p.Start + p.Length <= _left + columns)) ScrollSideways(places[0].Start - columns / 3 - _left);
    }

    protected override void OnRender(DrawingContext dc)
    {
        Theme theme = Theme.Current;
        dc.DrawRectangle(theme.Background, null, new Rect(RenderSize));
        if (_model.Content is not { } content) return;
        double half = SideWidth, labels = LabelWidth(content);
        DrawSide(dc, theme, content, right: false, 0, half, labels);
        DrawSide(dc, theme, content, right: true, half + Gap, half, labels);
        dc.DrawRectangle(theme.Header, null, new Rect(half, 0, Gap, ActualHeight));
        DrawMap(dc, theme, content);
    }

    private void DrawSide(DrawingContext dc, Theme theme, Comparison content, bool right, double x, double width, double labels)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip, height = Painter.LineHeight, character = Painter.CharWidth, textX = x + labels + Margin_;
        int columns = (int)((width - labels) / character) + 2;
        var (from, count) = _model.Current >= 0 && _model.Current < content.Differences.Count ? content.Differences[_model.Current] : (-1, 0);
        CompareHit? hit = _model.Found;
        dc.PushClip(new RectangleGeometry(new Rect(x, 0, width, ActualHeight)));
        dc.DrawRectangle(theme.Background2, null, new Rect(x, 0, labels, ActualHeight));
        for (int i = 0; i <= VisibleRows && _top + i < content.RowCount; i++)
        {
            int row = _top + i;
            double y = i * height;
            CompareCell? cell = content.Cell(row, right);
            if (content.DifferenceAt(row) >= 0)
            {
                Brush back = cell is null ? Missing : content.Cell(row, !right) is null ? right ? OnlyRight : OnlyLeft : Changed;
                dc.DrawRectangle(back, null, new Rect(x + labels, y, width - labels, height));
                if (row >= from && row < from + count) dc.DrawRectangle(theme.Cursor, null, new Rect(x, y, labels, height));
            }
            if (cell is null) continue;
            Painter.Draw(dc, cell.Label, theme.WindowText, x + Margin_, y, labels - 2 * Margin_ + 1, TextAlignment.Right, dpi);
            Mark(cell.Changes, Detail);
            if (hit?.Row == row) Mark(right ? hit.Right : hit.Left, Found);
            if (_left < cell.Text.Length)
                Painter.Draw(dc, cell.Text.Substring(_left, Math.Min(columns, cell.Text.Length - _left)), theme.WindowText, textX, y, (columns + 2) * character, TextAlignment.Left, dpi);

            void Mark(IReadOnlyList<(int Start, int Length)> places, Brush brush)
            {
                foreach (var (start, length) in places)
                {
                    int first = Math.Max(0, start - _left), last = Math.Min(columns, start + length - _left);
                    if (last > first) dc.DrawRectangle(brush, null, new Rect(textX + first * character, y, (last - first) * character, height));
                }
            }
        }
        dc.Pop();
    }

    private void DrawMap(DrawingContext dc, Theme theme, Comparison content)
    {
        double x = ActualWidth - MapWidth, scale = ActualHeight / Math.Max(content.RowCount, VisibleRows), drawn = -1;
        dc.DrawRectangle(theme.Background2, null, new Rect(x, 0, MapWidth, ActualHeight));
        foreach (var (row, count) in content.Differences)
        {
            double top = row * scale, bottom = Math.Max(top + 2, (row + count) * scale);
            if (bottom <= drawn + 0.5) continue; // thousands of differences on the same pixel
            Brush brush = content.Cell(row, true) is null ? MapLeft : content.Cell(row, false) is null ? MapRight : MapChanged;
            dc.DrawRectangle(brush, null, new Rect(x + 2, top, MapWidth - 4, bottom - top));
            drawn = bottom;
        }
        dc.DrawRectangle(Viewport, null, new Rect(x, _top * scale, MapWidth, Math.Max(3, VisibleRows * scale)));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        ScrollTo(_top);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Shift) ScrollSideways(-_sideways.Add(e.Delta, 8));
        else ScrollTo(_top - _wheel.Add(e.Delta, 3));
        e.Handled = true;
    }

    private void ScrollSideways(int columns)
    {
        _left = Math.Clamp(_left + columns, 0, MaxColumns);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        Point point = e.GetPosition(this);
        _onMap = point.X >= ActualWidth - MapWidth && CaptureMouse();
        if (_onMap) ScrollToMap(point.Y);
        else if (_top + (int)(point.Y / Painter.LineHeight) is var row && row < RowCount) _model.Select(row);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_onMap) ScrollToMap(e.GetPosition(this).Y);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _onMap = false;
        ReleaseMouseCapture();
    }

    private void ScrollToMap(double y) => ScrollTo((int)(y / ActualHeight * Math.Max(RowCount, VisibleRows)) - VisibleRows / 2);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Keyboard.Modifiers != 0) return;
        switch (e.Key)
        {
            case Key.Down: ScrollTo(_top + 1); break;
            case Key.Up: ScrollTo(_top - 1); break;
            case Key.PageDown or Key.Space: ScrollTo(_top + VisibleRows - 1); break;
            case Key.PageUp: ScrollTo(_top - VisibleRows + 1); break;
            case Key.Home: _left = 0; ScrollTo(0); break;
            case Key.End: ScrollTo(RowCount); break;
            case Key.Right: ScrollSideways(8); break;
            case Key.Left: ScrollSideways(-8); break;
            default: return;
        }
        e.Handled = true;
    }
}
