using System.Windows;
using System.Windows.Media;
using AlesteCommander.Controls;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Settings;

namespace AlesteCommander;

public static class ColorText
{
    /// <summary>Reads "#RRGGBB", "#AARRGGBB" or a name. Null when it is none of them.</summary>
    public static Color? Parse(string text)
    {
        try { return ColorConverter.ConvertFromString(text) as Color?; }
        catch (FormatException) { return null; }
    }
}

/// <summary>Brushes, fonts and measures derived from the settings. Rebuilt as a whole whenever they change.</summary>
public sealed class Theme
{
    public static Theme Current { get; private set; } = new(AppSettings.CreateDefault());

    /// <summary>Raised after Current was replaced.</summary>
    public static event Action? Changed;

    public AppSettings Settings { get; }
    public Brush Foreground { get; }
    public Brush Background { get; }
    public Brush Background2 { get; }
    public Brush Mark { get; }
    public Brush Cursor { get; }
    public Brush CursorText { get; }
    public Brush InactiveCursor { get; }
    public Brush Header { get; }
    public Brush WindowText { get; }
    public Brush GaugeBack { get; }
    public Brush GaugeFill { get; }
    public Brush GaugeFull { get; }
    public Pen HeaderLine { get; }

    public TextPainter ListText { get; }
    public TextPainter HeaderText { get; }
    public TextPainter MonoText { get; }
    public double RowHeight { get; }
    public double IconSize { get; }

    private readonly Highlighter _highlighter;
    private readonly Brush[] _highlightBrushes;

    private Theme(AppSettings settings)
    {
        Settings = settings;
        ColorSettings c = settings.Colors;
        Foreground = Brush(c.Foreground, Colors.Lime);
        Background = Brush(c.Background, Colors.Black);
        Background2 = Brush(c.Background2, Color.FromRgb(20, 20, 20));
        Mark = Brush(c.Mark, Colors.Red);
        Cursor = Brush(c.Cursor, Colors.Gray);
        CursorText = Brush(c.CursorText, Colors.White);
        InactiveCursor = Brush(c.InactiveCursor, Color.FromRgb(128, 128, 128));
        Header = Brush(c.Header, Color.FromRgb(62, 62, 62));
        WindowText = Brush(c.WindowText, Colors.White);
        GaugeBack = Brush(c.GaugeBack, Colors.White);
        GaugeFull = Brush(c.GaugeFull, Colors.Red);
        GaugeFill = new LinearGradientBrush(ParseColor(c.GaugeStart, Colors.Green), ParseColor(c.GaugeEnd, Colors.Yellow), 0);
        GaugeFill.Freeze();
        HeaderLine = new Pen(Brush("#5A5A5A", Colors.Gray), 1);
        HeaderLine.Freeze();

        ListText = new TextPainter(settings.FontFamily, ParseWeight(settings.FontWeight), settings.FontSize);
        HeaderText = new TextPainter("Segoe UI", FontWeights.Normal, 12.5);
        MonoText = new TextPainter(settings.MonoFont, FontWeights.Normal, settings.MonoFontSize);
        IconSize = settings.IconSize;
        RowHeight = Math.Ceiling(Math.Max(ListText.LineHeight, IconSize) + settings.RowSpacing);

        _highlighter = new Highlighter(settings.Highlights);
        _highlightBrushes = settings.Highlights.Select(h => Brush(h.Color, Colors.White)).ToArray();
    }

    private static readonly (string Key, double Opacity)[] AccentBrushes =
    [
        ("AccentFillColorDefaultBrush", 1), ("AccentFillColorSecondaryBrush", 0.9), ("AccentFillColorTertiaryBrush", 0.8),
        ("AccentFillColorSelectedTextBackgroundBrush", 1), ("TextControlSelectionHighlightColor", 1), ("TextControlFocusedBorderBrush", 1), ("TextControlElevationBorderFocusedBrush", 1), ("TextControlBorderBrushFocused", 1),
        ("DatePickerFocusedBorderBrush", 1), ("DatePickerBorderBrushFocused", 1), ("ComboBoxBorderBrushFocused", 1),
        ("CalendarViewSelectedBackground", 1), ("CalendarViewSelectedBorderBrush", 1), ("CalendarViewTodayBackground", 1),
        ("RadioButtonOuterEllipseCheckedFill", 1), ("RadioButtonCheckOuterEllipseCheckedFillPointerOver", 0.9), ("RadioButtonCheckOuterEllipseCheckedFillPressed", 0.8),
        ("RadioButtonOuterEllipseCheckedStroke", 1), ("RadioButtonOuterEllipseCheckedStrokePointerOver", 0.9), ("RadioButtonCheckOuterEllipseCheckedStrokePressed", 0.8),
        ("CheckBoxCheckBackgroundFillChecked", 1), ("CheckBoxCheckBackgroundFillCheckedPointerOver", 0.9), ("CheckBoxCheckBackgroundFillCheckedPressed", 0.8),
        ("CheckBoxCheckBackgroundStrokeChecked", 1), ("CheckBoxCheckBackgroundStrokeCheckedPointerOver", 0.9), ("CheckBoxCheckBackgroundStrokeCheckedPressed", 0.8),
        ("ProgressBarForeground", 1), ("ComboBoxItemPillFillBrush", 1), ("TreeViewItemSelectionIndicatorForeground", 1),
    ];

    private static readonly string[] AccentTextBrushes = ["TextOnAccentFillColorPrimaryBrush", "TextOnAccentFillColorSecondaryBrush", "TextOnAccentFillColorSelectedTextBrush", "CheckBoxCheckGlyphForeground", "CheckBoxCheckGlyphForegroundPressed",
        "RadioButtonCheckGlyphFill", "RadioButtonCheckGlyphFillPointerOver", "RadioButtonCheckGlyphFillPressed"];

    public static void Apply(AppSettings settings)
    {
        Current = new Theme(settings);
        if (Application.Current is { } app)
        {
            ColorSettings c = settings.Colors;
            app.Resources["Ac.Window"] = Brush(c.Window, Color.FromRgb(53, 53, 53));
            app.Resources["Ac.WindowText"] = Current.WindowText;
            app.Resources["Ac.Header"] = Current.Header;
            app.Resources["Ac.Tab"] = Brush(c.Tab, Color.FromRgb(93, 93, 93));
            app.Resources["Ac.ActivePath"] = Brush(c.ActivePath, Colors.DodgerBlue);
            app.Resources["Ac.ActivePathText"] = Brush(c.ActivePathText, Colors.White);
            app.Resources["Ac.ListBack"] = Current.Background;
            app.Resources["Ac.Foreground"] = Current.Foreground;

            // The Fluent controls would use the accent color of Windows. Here it is the color of the active path.
            Color accent = ParseColor(c.ActivePath, Colors.DodgerBlue);
            foreach (var (key, opacity) in AccentBrushes)
            {
                var brush = new SolidColorBrush(accent) { Opacity = opacity };
                brush.Freeze();
                app.Resources[key] = brush;
            }
            foreach (string key in AccentTextBrushes) app.Resources[key] = Brushes.White;
        }
        Changed?.Invoke();
    }

    /// <summary>Stores the row color in the items, so drawing never has to evaluate rules. Safe on any thread.</summary>
    public void Colorize(IEnumerable<FileItem> items)
    {
        long now = DateTime.UtcNow.Ticks;
        foreach (FileItem item in items)
        {
            int rule = _highlighter.Match(item, now);
            item.HighlightCache = rule < 0 ? Foreground : _highlightBrushes[rule];
        }
    }

    public static Color ParseColor(string text, Color fallback) => ColorText.Parse(text) ?? fallback;

    public static Brush Brush(string text, Color fallback)
    {
        var brush = new SolidColorBrush(ParseColor(text, fallback));
        brush.Freeze();
        return brush;
    }

    public static FontWeight ParseWeight(string text)
    {
        try { return (FontWeight)new FontWeightConverter().ConvertFromInvariantString(text)!; }
        catch (Exception e) when (e is FormatException or NotSupportedException) { return FontWeights.Normal; }
    }
}
