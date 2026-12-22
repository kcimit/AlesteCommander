using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Settings;

namespace AlesteCommander.Controls;

/// <summary>Column titles: click to sort, drag a border to resize.</summary>
public sealed class FileListHeader : FrameworkElement
{
    private static readonly string[] Titles = ["Name", "Ext", "Size", "Date", "Attr"];
    private SortSpec _sort;
    private int _dragged = -1;
    private double _dragStart, _widthStart;

    public FileListHeader()
    {
        Height = 22;
        ClipToBounds = true;
        Loaded += (_, _) => Theme.Changed += InvalidateVisual;
        Unloaded += (_, _) => Theme.Changed -= InvalidateVisual;
    }

    public event Action<SortField>? SortRequested;
    /// <summary>The shared column settings were changed by dragging.</summary>
    public event Action? ColumnsChanged;

    public SortSpec Sort
    {
        get => _sort;
        set { _sort = value; InvalidateVisual(); }
    }

    private static double[] Edges(ColumnLayout layout) => [layout.Name, layout.Extension, layout.Size, layout.Date, layout.Attributes, layout.Width];

    protected override void OnRender(DrawingContext dc)
    {
        Theme theme = Theme.Current;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(theme.Header, null, new Rect(RenderSize));
        double[] edges = Edges(ColumnLayout.For(ActualWidth, theme.Settings.Columns));
        double y = (ActualHeight - theme.HeaderText.LineHeight) / 2;
        for (int i = 0; i < Titles.Length; i++)
        {
            double x = edges[i] + (i == 0 ? 7 : 3);
            theme.HeaderText.Draw(dc, Titles[i], theme.WindowText, x, y, edges[i + 1] - x - 2, TextAlignment.Left, dpi);
            if ((int)_sort.Field == i)
            {
                double left = x + theme.HeaderText.Measure(Titles[i]) + 7, middle = ActualHeight / 2;
                int up = _sort.Descending ? -1 : 1;
                var arrow = new StreamGeometry();
                using (StreamGeometryContext g = arrow.Open())
                {
                    g.BeginFigure(new Point(left, middle + 2.5 * up), true, true);
                    g.LineTo(new Point(left + 4, middle - 2.5 * up), true, false);
                    g.LineTo(new Point(left + 8, middle + 2.5 * up), true, false);
                }
                if (left + 8 < edges[i + 1]) dc.DrawGeometry(theme.Foreground, null, arrow);
            }
            if (i > 0) dc.DrawLine(theme.HeaderLine, new Point(Math.Round(edges[i]) + 0.5, 3), new Point(Math.Round(edges[i]) + 0.5, ActualHeight - 3));
        }
    }

    /// <summary>Index of the column whose left border is at x.</summary>
    private int BorderAt(double x)
    {
        double[] edges = Edges(ColumnLayout.For(ActualWidth, Theme.Current.Settings.Columns));
        for (int i = 1; i < Titles.Length; i++)
            if (Math.Abs(edges[i] - x) < 4) return i;
        return -1;
    }

    private static double Get(ColumnSettings c, int column) => column switch { 1 => c.Extension, 2 => c.Size, 3 => c.Date, _ => c.Attributes };

    private static void Set(ColumnSettings c, int column, double width)
    {
        width = Math.Clamp(width, 24, 600);
        switch (column)
        {
            case 1: c.Extension = width; break;
            case 2: c.Size = width; break;
            case 3: c.Date = width; break;
            case 4: c.Attributes = width; break;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        double x = e.GetPosition(this).X;
        if (_dragged < 0) { Cursor = BorderAt(x) > 0 ? Cursors.SizeWE : Cursors.Arrow; return; }
        Set(Theme.Current.Settings.Columns, _dragged, _widthStart - (x - _dragStart));
        ColumnsChanged?.Invoke();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        double x = e.GetPosition(this).X;
        _dragged = BorderAt(x);
        e.Handled = true;
        if (_dragged > 0)
        {
            (_dragStart, _widthStart) = (x, Get(Theme.Current.Settings.Columns, _dragged));
            CaptureMouse();
            return;
        }
        double[] edges = Edges(ColumnLayout.For(ActualWidth, Theme.Current.Settings.Columns));
        for (int i = 0; i < Titles.Length; i++)
            if (x >= edges[i] && x < edges[i + 1]) { SortRequested?.Invoke((SortField)i); return; }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _dragged = -1;
        ReleaseMouseCapture();
    }
}

/// <summary>Used space of a drive with the green to yellow gradient; red when nearly full.</summary>
public sealed class SpaceGauge : FrameworkElement
{
    private double _used;

    /// <summary>0 to 1, negative when unknown.</summary>
    public double Used
    {
        get => _used;
        set { _used = value; InvalidateVisual(); }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_used < 0) return;
        Theme theme = Theme.Current;
        var all = new Rect(RenderSize);
        dc.DrawRectangle(theme.GaugeBack, null, all);
        // The gradient spans the whole bar and is uncovered up to the used part.
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth * Math.Min(1, _used), ActualHeight)));
        dc.DrawRectangle(_used > 0.9 ? theme.GaugeFull : theme.GaugeFill, null, all);
        dc.Pop();
    }
}
