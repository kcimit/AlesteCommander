using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Controls;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Dialogs;

/// <summary>A message with a row of buttons. Returns the index of the pressed one, or -1.</summary>
public sealed class MessageDialog : DialogBase
{
    private int _result = -1;

    private MessageDialog(Window? owner, string title, string message, IReadOnlyList<string> buttons, int standard) : base(owner, title, buttons.Count > 5 ? 700 : 480)
    {
        var controls = buttons.Select((text, i) => Ui.Button(text, () => { _result = i; Close(); }, i == standard)).ToArray();
        foreach (Button button in controls) button.MinWidth = buttons.Count > 3 ? 70 : 88;
        SetBody(Ui.Stack(new ScrollViewer { MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = Ui.Text(message, 14) }, Ui.ButtonBar(controls)));
        Loaded += (_, _) => controls[standard].Focus();
        // A key that is still held down from before must not answer a question that nobody has read.
        PreviewKeyDown += (_, e) => { if (e.IsRepeat && e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Tab)) e.Handled = true; };
        // The first letter of a button works as a shortcut; the first of several with the same letter wins. C is always "Cancel", never "Connect" or "Continue".
        KeyDown += (_, e) =>
        {
            int index = e.Key is < Key.A or > Key.Z ? -1 : buttons.ToList().FindIndex(b => b.StartsWith(e.Key.ToString(), StringComparison.OrdinalIgnoreCase));
            if (e.Key == Key.C && buttons.ToList().IndexOf("Cancel") is >= 0 and var cancel) index = cancel;
            if (index >= 0 && Keyboard.Modifiers == 0) { _result = index; Close(); }
            else if (e.Key is Key.Left or Key.Right) (Keyboard.FocusedElement as UIElement)?.MoveFocus(new TraversalRequest(e.Key == Key.Left ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
        };
    }

    public static int Show(Window? owner, string title, string message, IReadOnlyList<string> buttons, int standard = 0)
    {
        var dialog = new MessageDialog(owner, title, message, buttons, standard);
        try { dialog.ShowDialog(); }
        catch { dialog.Close(); throw; } // it would stay as an empty window
        return dialog._result;
    }

    /// <param name="careful">Enter cancels. For a question that comes late, when the user may be typing something else.</param>
    public static bool Confirm(Window? owner, string title, string message, string action = "Yes", bool careful = false) => Show(owner, title, message, [action, "Cancel"], careful ? 1 : 0) == 0;
}

/// <summary>Asks for one line of text.</summary>
public sealed class InputDialog : DialogBase
{
    private string? _result;

    private InputDialog(Window? owner, string title, string prompt, string text, IReadOnlyList<string>? history, bool multiline) : base(owner, title, 560)
    {
        TextBox edit = Ui.Edit(text);
        if (multiline) { edit.AcceptsReturn = true; edit.Height = 140; edit.VerticalContentAlignment = VerticalAlignment.Top; edit.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; }
        void Accept() { _result = edit.Text; Close(); }
        SetBody(Ui.Stack(Ui.Text(prompt).Margin(0, 0, 0, 8), Ui.WithHistory(edit, history ?? []),
            Ui.ButtonBar(Ui.Button("OK", Accept, isDefault: !multiline), Ui.Button("Cancel", Close))));
        if (multiline) PreviewKeyDown += (_, e) => { if (e.Key == Key.F2 || (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)) { e.Handled = true; Accept(); } };
        Loaded += (_, _) => { edit.Focus(); edit.SelectAll(); };
    }

    public static string? Show(Window? owner, string title, string prompt, string text = "", IReadOnlyList<string>? history = null, bool multiline = false)
    {
        var dialog = new InputDialog(owner, title, prompt, text, history, multiline);
        dialog.ShowDialog();
        return dialog._result;
    }
}

/// <summary>Asks for a mask. The search templates stand below it, as in Double Commander: one that is chosen appears in the field as ">name".</summary>
public sealed class MaskDialog : DialogBase
{
    private string? _result;

    private MaskDialog(Window? owner, string title, IReadOnlyList<string> history, IReadOnlyList<string> templates) : base(owner, title, 560)
    {
        TextBox edit = Ui.Edit(history.FirstOrDefault() ?? "*.*");
        void Accept() { _result = edit.Text; Close(); }
        var list = new ListBox { ItemsSource = templates, MaxHeight = 240, ItemContainerStyle = (Style)FindResource("Ac.ListItem"), Background = (Brush)FindResource("Ac.Field") };
        list.SelectionChanged += (_, _) => { if (list.SelectedItem is string name) edit.Text = ">" + name; };
        list.MouseDoubleClick += (_, e) => { if (ItemsControl.ContainerFromElement(list, (DependencyObject)e.OriginalSource) is ListBoxItem) Accept(); };
        edit.TextChanged += (_, _) => list.SelectedItem = templates.FirstOrDefault(t => edit.Text == ">" + t);
        StackPanel choice = Ui.Stack(Ui.Text("Or a search template (\"Find files\" saves them):").Margin(0, 14, 0, 8), list);
        if (templates.Count == 0) choice.Visibility = Visibility.Collapsed;
        SetBody(Ui.Stack(Ui.Text("Mask, for example *.jpg;*.png|thumb* (arrow down shows earlier ones):").Margin(0, 0, 0, 8), Ui.WithHistory(edit, history), choice,
            Ui.ButtonBar(Ui.Button("OK", Accept, isDefault: true), Ui.Button("Cancel", Close))));
        Loaded += (_, _) => { edit.Focus(); edit.SelectAll(); };
    }

    public static string? Show(Window? owner, string title, IReadOnlyList<string> history, IReadOnlyList<string> templates)
    {
        var dialog = new MaskDialog(owner, title, history, templates);
        dialog.ShowDialog();
        return dialog._result;
    }
}

/// <summary>Asks for a password without showing it.</summary>
public sealed class PasswordDialog : DialogBase
{
    private string? _result;

    private PasswordDialog(Window? owner, string prompt) : base(owner, "Password", 460)
    {
        var edit = new PasswordBox { MinHeight = 30, Padding = new Thickness(6, 4, 6, 4) };
        SetBody(Ui.Stack(Ui.Text(prompt).Margin(0, 0, 0, 8), edit,
            Ui.ButtonBar(Ui.Button("OK", () => { _result = edit.Password; Close(); }, isDefault: true), Ui.Button("Cancel", Close))));
        Loaded += (_, _) => edit.Focus();
    }

    public static string? Show(Window? owner, string prompt)
    {
        var dialog = new PasswordDialog(owner, prompt);
        dialog.ShowDialog();
        return dialog._result;
    }
}

/// <summary>Target and options of a copy or move.</summary>
public sealed class CopyDialog : DialogBase
{
    public sealed record Result(string Target, ConflictChoice? Policy, bool Queue, bool Verify);

    private Result? _result;

    private CopyDialog(Window owner, bool move, string subject, string target, bool verify) : base(owner, move ? "Move" : "Copy", 680)
    {
        TextBox edit = Ui.Edit(target);
        (string Text, ConflictChoice? Choice)[] policies = [("Ask when files exist", null), ("Overwrite all", ConflictChoice.OverwriteAll), ("Overwrite older", ConflictChoice.OverwriteOlder),
            ("Overwrite if the size is different", ConflictChoice.OverwriteOtherSize), ("Skip all", ConflictChoice.SkipAll), ("Rename automatically", ConflictChoice.RenameAll)];
        ComboBox policy = Ui.Combo(policies.Select(p => p.Text));
        CheckBox check = Ui.Check("Verify: read the copies back and compare them", verify);
        void Accept(bool queue)
        {
            _result = new Result(edit.Text, policies[policy.SelectedIndex].Choice, queue, check.IsChecked == true);
            Close();
        }
        SetBody(Ui.Stack(Ui.Text($"{(move ? "Move" : "Copy")} {subject} to:", 14).Margin(0, 0, 0, 8), edit, policy.Margin(0, 10, 0, 0), check.Margin(0, 8, 0, 0),
            Ui.ButtonBar(Ui.Button(move ? "Move" : "Copy", () => Accept(false), isDefault: true), Ui.Button("Queue (F2)", () => Accept(true)), Ui.Button("Cancel", Close))));
        Loaded += (_, _) => { edit.Focus(); edit.SelectAll(); };
        int step = 0;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F2) Accept(true);
            else if (e.Key is Key.F5 or Key.F6)
            {
                // Cycles through: only the name, name with extension, everything.
                int name = edit.Text.LastIndexOf('\\') + 1, dot = edit.Text.LastIndexOf('.');
                if (dot < name) dot = edit.Text.Length;
                (int start, int length) = (step++ % 3) switch { 0 => (name, dot - name), 1 => (name, edit.Text.Length - name), _ => (0, edit.Text.Length) };
                edit.Select(start, length);
            }
            else return;
            e.Handled = true;
        };
    }

    public static Result? Show(Window owner, bool move, string subject, string target, bool verify)
    {
        var dialog = new CopyDialog(owner, move, subject, target, verify);
        dialog.ShowDialog();
        return dialog._result;
    }
}

public sealed class PackDialog : DialogBase
{
    public sealed record Result(string Archive, string Format, CompressionLevel Level, bool DeleteSources);

    private Result? _result;

    private PackDialog(Window owner, string subject, string archive) : base(owner, "Pack files", 680)
    {
        TextBox edit = Ui.Edit(archive + ".zip");
        ComboBox format = Ui.Combo(PackOperation.Formats);
        ComboBox level = Ui.Combo(["Normal", "Fastest", "Smallest", "Store only"]);
        CheckBox delete = Ui.Check("Delete the files after packing");
        format.SelectionChanged += (_, _) =>
        {
            string stem = PackOperation.Formats.OrderByDescending(f => f.Length).Where(f => edit.Text.EndsWith("." + f, StringComparison.OrdinalIgnoreCase)).Select(f => edit.Text[..^(f.Length + 1)]).FirstOrDefault() ?? edit.Text;
            edit.Text = $"{stem}.{format.SelectedItem}";
            level.IsEnabled = format.SelectedIndex == 0;
        };
        SetBody(Ui.Stack(Ui.Text($"Pack {subject} into:", 14).Margin(0, 0, 0, 8), edit,
            Ui.Form(("Format", format), ("Compression (zip)", level), (null, delete)).Margin(0, 8, 0, 0),
            Ui.ButtonBar(Ui.Button("Pack", () =>
            {
                CompressionLevel[] levels = [CompressionLevel.Optimal, CompressionLevel.Fastest, CompressionLevel.SmallestSize, CompressionLevel.NoCompression];
                _result = new Result(edit.Text.Trim(), (string)format.SelectedItem, levels[level.SelectedIndex], delete.IsChecked == true);
                Close();
            }, isDefault: true), Ui.Button("Cancel", Close))));
        Loaded += (_, _) => { edit.Focus(); int name = edit.Text.LastIndexOf('\\') + 1; edit.Select(name, Math.Max(0, edit.Text.Length - name - 4)); };
    }

    public static Result? Show(Window owner, string subject, string archive)
    {
        var dialog = new PackDialog(owner, subject, archive);
        dialog.ShowDialog();
        return dialog._result;
    }
}

public sealed class ExtractDialog : DialogBase
{
    public sealed record Result(string Target, bool Overwrite, bool SeparateDirectories);

    private Result? _result;

    private ExtractDialog(Window owner, string subject, string target) : base(owner, "Extract files", 680)
    {
        TextBox edit = Ui.Edit(target);
        CheckBox overwrite = Ui.Check("Overwrite existing files"), separate = Ui.Check("Each archive into its own directory");
        SetBody(Ui.Stack(Ui.Text($"Extract {subject} to:", 14).Margin(0, 0, 0, 8), edit, overwrite.Margin(0, 8, 0, 0), separate,
            Ui.ButtonBar(Ui.Button("Extract", () => { _result = new Result(edit.Text.Trim(), overwrite.IsChecked == true, separate.IsChecked == true); Close(); }, isDefault: true), Ui.Button("Cancel", Close))));
        Loaded += (_, _) => { edit.Focus(); edit.SelectAll(); };
    }

    public static Result? Show(Window owner, string subject, string target)
    {
        var dialog = new ExtractDialog(owner, subject, target);
        dialog.ShowDialog();
        return dialog._result;
    }
}

/// <summary>Shown when a target file exists already.</summary>
public sealed class ConflictDialog : DialogBase
{
    private (ConflictChoice, string?) _result = (ConflictChoice.Cancel, null);

    private ConflictDialog(Window? owner, Conflict conflict, bool isOnly) : base(owner, "File exists", 720)
    {
        static string Describe(FileItem item) => $"{SizeFormat.FormatExact(item.Length)} bytes,  {Theme.Current.Settings.Behavior.DateText(item)}";
        static string Age(FileItem item, FileItem other) => item.ModifiedUtcTicks > other.ModifiedUtcTicks ? "   (newer)" : item.ModifiedUtcTicks == other.ModifiedUtcTicks ? "   (same date)" : "";
        TextBox name = Ui.Edit(conflict.FreeName ?? Path.GetFileName(PathUtil.UniqueName(conflict.Target.FullPath)));
        Button Choice(string text, ConflictChoice choice, bool standard = false) => Ui.Button(text, () => { _result = (choice, name.Text.Trim()); Close(); }, standard);

        var buttons = new WrapPanel { Margin = new Thickness(-8, 10, 0, 0) };
        Button overwrite = Choice("Overwrite", ConflictChoice.Overwrite, true);
        Button size = Choice("Overwrite if the size is different", ConflictChoice.OverwriteOtherSize);
        if (!conflict.HasSize) size.Visibility = Visibility.Collapsed;
        Button cancel = Choice("Cancel", ConflictChoice.Cancel);
        foreach (Button button in isOnly ? [overwrite, cancel] : new[]
                 {
                     overwrite, Choice("Overwrite all", ConflictChoice.OverwriteAll), Choice("Overwrite older", ConflictChoice.OverwriteOlder), size,
                     Choice("Skip", ConflictChoice.Skip), Choice("Skip all", ConflictChoice.SkipAll), Choice("Rename all", ConflictChoice.RenameAll), cancel,
                 })
        {
            button.MinWidth = 78;
            button.Padding = new Thickness(10, 5, 10, 6);
            button.Margin = new Thickness(8, 4, 0, 4);
            buttons.Children.Add(button);
        }
        var rename = new DockPanel();
        Button apply = Choice("Use this name", ConflictChoice.Rename);
        DockPanel.SetDock(apply, Dock.Right);
        rename.Children.Add(apply);
        rename.Children.Add(name);
        // Enter belongs to the button beside the name here, not to "Overwrite".
        name.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            _result = (ConflictChoice.Rename, name.Text.Trim());
            Close();
        };

        // The question can come while Enter is still held down from before, such as after a new name. That must not overwrite anything.
        PreviewKeyDown += (_, e) => { if (e.IsRepeat && (e.Key == Key.Enter || (e.Key == Key.Space && !name.IsKeyboardFocused))) e.Handled = true; };

        TextBlock note = Ui.Text(conflict.Note ?? "");
        note.Foreground = Brushes.Orange;
        if (conflict.Note is null) note.Visibility = Visibility.Collapsed;
        SetBody(Ui.Stack(
            Ui.Text("Overwrite this file?" + (conflict.Target.IsReadOnly ? "  It is write protected." : ""), 14),
            Ui.Text(conflict.Target.FullPath, 14).Margin(0, 6, 0, 0), Ui.Text(Describe(conflict.Target) + Age(conflict.Target, conflict.Source), dim: true), note,
            Ui.Text("With this file:", 14).Margin(0, 12, 0, 0),
            Ui.Text(conflict.Source.FullPath, 14).Margin(0, 6, 0, 0), Ui.Text(Describe(conflict.Source) + Age(conflict.Source, conflict.Target), dim: true),
            rename.Margin(0, 14, 0, 0), buttons));
        Loaded += (_, _) => overwrite.Focus();
    }

    /// <param name="isOnly">There are no other files, so nothing to skip and nothing to decide for all.</param>
    public static (ConflictChoice Choice, string? NewName) Show(Window? owner, Conflict conflict, bool isOnly = false)
    {
        var dialog = new ConflictDialog(owner, conflict, isOnly);
        dialog.ShowDialog();
        return dialog._result;
    }
}
