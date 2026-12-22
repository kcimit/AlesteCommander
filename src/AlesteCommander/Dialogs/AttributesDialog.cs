using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Dialogs;

/// <summary>
/// Attributes and times of the marked files, as Double Commander's "Change attributes". A box with a dash leaves the attribute of each file as it is.
/// It is there where the files differ, and in every box as soon as the files inside the directories are changed too, as those are not known here.
/// </summary>
public sealed class AttributesDialog : DialogBase
{
    /// <summary>Of the file whose times are shown at first.</summary>
    public sealed record Times(DateTime Created, DateTime Modified, DateTime Accessed);

    private static readonly (string Label, FileAttributes Flag)[] Flags = [("Read only", FileAttributes.ReadOnly), ("Hidden", FileAttributes.Hidden), ("System", FileAttributes.System), ("Archive", FileAttributes.Archive)];

    private readonly List<(CheckBox Box, bool? Before)> _attributes = [];
    private readonly List<(CheckBox Box, TextBox Text)> _times = [];
    private readonly CheckBox _recursive = Ui.Check("Including subfolders");
    private readonly TextBlock _hint = Ui.Text("", 12.5, dim: true);
    private readonly Button _ok;
    private readonly string _format;
    private AttributeChange? _result;

    private AttributesDialog(Window owner, IReadOnlyList<FileItem> items, Times? times, string format) : base(owner, "Change attributes", 470)
    {
        _format = format;
        var attributes = new UniformGrid { Columns = 2 };
        foreach (var (label, flag) in Flags)
        {
            int set = items.Count(i => (i.Attributes & flag) != 0);
            bool? before = set == items.Count ? true : set == 0 ? false : null;
            CheckBox box = Ui.Check(label);
            (box.IsThreeState, box.IsChecked) = (before is null, before);
            box.Click += (_, _) => Check();
            _attributes.Add((box, before));
            attributes.Children.Add(box);
        }

        var dates = new Grid();
        dates.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dates.ColumnDefinitions.Add(new ColumnDefinition());
        (string Label, DateTime? Value)[] rows = [("Created:", times?.Created), ("Modified:", times?.Modified), ("Accessed:", times?.Accessed)];
        for (int row = 0; row < rows.Length; row++)
        {
            dates.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            CheckBox box = Ui.Check(rows[row].Label).Margin(0, 4, 14, 4);
            TextBox text = Ui.Edit(rows[row].Value is { } value ? Write(value) : "").Margin(0, 4, 0, 4);
            // Typing a date means that it is wanted.
            text.TextChanged += (_, _) => { box.IsChecked = true; Check(); };
            box.Click += (_, _) => Check();
            Grid.SetRow(box, row);
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            dates.Children.Add(box);
            dates.Children.Add(text);
            _times.Add((box, text));
        }

        _recursive.IsEnabled = items.Any(i => i is { IsDirectory: true, IsLink: false });
        _recursive.Checked += (_, _) => Inside(true);
        _recursive.Unchecked += (_, _) => Inside(false);
        _ok = Ui.Button("OK", Accept, isDefault: true);
        string first = PathUtil.FileName(items[0].FullPath);
        SetBody(Ui.Stack(
            Ui.Text(items.Count == 1 ? $"\"{first}\"" : $"{items.Count} items. The times are those of \"{first}\".").Margin(0, 0, 0, 12),
            Ui.Text("Attributes", 12.5, dim: true).Margin(0, 0, 0, 2), attributes,
            Ui.Text("Times", 12.5, dim: true).Margin(0, 12, 0, 2), dates,
            _recursive.Margin(0, 10, 0, 0), _hint.Margin(0, 8, 0, 0),
            Ui.ButtonBar(_ok, Ui.Button("Cancel", Close))));
        Check();
        Loaded += (_, _) => _attributes[0].Box.Focus();
    }

    /// <summary>Null when nothing is to change.</summary>
    /// <param name="format">How the panels show dates. A date in another form of this country is understood as well.</param>
    public static AttributeChange? Show(Window owner, IReadOnlyList<FileItem> items, Times? times, string format)
    {
        var dialog = new AttributesDialog(owner, items, times, format);
        dialog.ShowDialog();
        return dialog._result is { ChangesNothing: false } result ? result : null;
    }

    private string Write(DateTime time)
    {
        try { return time.ToString(_format, CultureInfo.CurrentCulture); }
        catch (FormatException) { return time.ToString("G", CultureInfo.CurrentCulture); }
    }

    /// <summary>Windows counts from 1601 on.</summary>
    private DateTime? Read(string text)
    {
        const DateTimeStyles spaces = DateTimeStyles.AllowWhiteSpaces;
        bool known = DateTime.TryParseExact(text, _format, CultureInfo.CurrentCulture, spaces, out DateTime time) || DateTime.TryParse(text, CultureInfo.CurrentCulture, spaces, out time);
        return known && time.Year >= 1601 ? time : null;
    }

    /// <summary>The files inside are not known, so only what is set on purpose may change there.</summary>
    private void Inside(bool on)
    {
        foreach (var (box, before) in _attributes)
        {
            if (on && box.IsChecked == before) box.IsChecked = null;
            else if (!on && box.IsChecked is null) box.IsChecked = before;
            box.IsThreeState = on || before is null;
        }
        Check();
    }

    private void Check()
    {
        string? wrong = _times.FirstOrDefault(t => t.Box.IsChecked == true && Read(t.Text.Text) is null).Box?.Content as string;
        _ok.IsEnabled = wrong is null;
        _hint.Text = wrong is not null ? $"{wrong.TrimEnd(':')}: this is not a date. Write it as {Write(new DateTime(2026, 12, 31, 18, 30, 0))}."
            : _attributes.Any(a => a.Box.IsThreeState) ? "A box with a dash leaves the attribute as it is." : "";
    }

    private void Accept()
    {
        bool inside = _recursive.IsChecked == true;
        // Without the files inside, a box that was not touched changes nothing.
        bool? Attribute(int index) => _attributes[index] is var (box, before) && (inside || box.IsChecked != before) ? box.IsChecked : null;
        DateTime? Time(int index) => _times[index].Box.IsChecked == true ? Read(_times[index].Text.Text) : null;
        _result = new AttributeChange
        {
            ReadOnly = Attribute(0), Hidden = Attribute(1), System = Attribute(2), Archive = Attribute(3),
            Created = Time(0), Modified = Time(1), Accessed = Time(2), Recursive = inside,
        };
        Close();
    }
}
