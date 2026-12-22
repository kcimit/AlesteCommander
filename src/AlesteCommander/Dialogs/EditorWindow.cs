using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Dialogs;

/// <summary>F4: a plain text editor that keeps the encoding and line ends of the file.</summary>
public sealed class EditorWindow : Window
{
    private const long SizeLimit = 32 << 20;

    private readonly TextBox _text = new()
    {
        AcceptsReturn = true, AcceptsTab = true, BorderThickness = new Thickness(0), Padding = new Thickness(6, 4, 6, 4), IsUndoEnabled = true, UndoLimit = 1000,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Style = null,
    };
    private readonly TextBlock _status = new() { Margin = new Thickness(6, 3, 6, 3), FontSize = 12.5 };
    private readonly TextBox _find = Ui.Edit("", 220), _replace = Ui.Edit("", 220);
    private readonly CheckBox _case = Ui.Check("Case");
    private readonly DockPanel _findBar = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(6, 4, 6, 4), LastChildFill = false };

    private string _path;
    private Encoding _encoding = TextEncoding.Utf8;
    /// <summary>What all lines of the file end with. Null when they differ: then every line keeps its own end, and new ones get CR LF.</summary>
    private string? _lineEnd = "\r\n";
    private string _saved = "";
    /// <summary>The file contains bytes that are no text in its encoding. Saving replaces them, so it asks first.</summary>
    private bool _losesBytes;
    /// <summary>Time and size of the file when it was read or written here; null when it did not exist.</summary>
    private (long Time, long Length)? _stamp;

    private EditorWindow(Window owner, string path)
    {
        _path = path;
        Width = Math.Max(700, owner.ActualWidth * 0.7);
        Height = Math.Max(500, owner.ActualHeight * 0.85);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        this.SetResourceReference(BackgroundProperty, "Ac.Window");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Ac.WindowText");
        _text.Background = Theme.Current.Background;
        _text.Foreground = _text.CaretBrush = Theme.Current.WindowText;
        _text.FontFamily = new FontFamily(Theme.Current.Settings.MonoFont);
        _text.FontSize = Theme.Current.Settings.MonoFontSize;
        _text.SelectionChanged += (_, _) => UpdateStatus();

        foreach (UIElement element in new UIElement[]
                 {
                     Ui.Text("Find", wrap: false).Margin(0, 0, 6, 0), _find, Ui.Text("Replace", wrap: false).Margin(12, 0, 6, 0), _replace, _case.Margin(10, 0, 0, 0),
                     Ui.Button("Next", () => Find(false)), Ui.Button("Replace", ReplaceOne), Ui.Button("All", ReplaceAll),
                 })
            _findBar.Children.Add(element);
        _find.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { Find(Keyboard.Modifiers == ModifierKeys.Shift); e.Handled = true; } };
        _replace.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { ReplaceOne(); e.Handled = true; } };

        var layout = new DockPanel();
        DockPanel.SetDock(_findBar, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        layout.Children.Add(_findBar);
        layout.Children.Add(_status);
        layout.Children.Add(_text);
        Content = layout;
        PreviewKeyDown += OnKey;
        Closing += (_, e) => e.Cancel = !CanClose();
        Closed += (_, _) => owner.Activate();
        Loaded += (_, _) => _text.Focus();
    }

    public bool IsModified => _text.Text != _saved;

    public static async Task OpenAsync(Window owner, string path)
    {
        try
        {
            var window = new EditorWindow(owner, path);
            window._stamp = NativeFind.Stamp(path);
            if (window._stamp is { } stamp)
            {
                if (stamp.Length > SizeLimit) throw new IOException($"The built-in editor opens files up to {SizeFormat.Format(SizeLimit)}. Set an external editor in the settings for bigger ones.");
                byte[] bytes = await File.ReadAllBytesAsync(PathUtil.Extended(path));
                if (TextEncoding.LooksBinary(bytes.AsSpan(0, Math.Min(8192, bytes.Length))) &&
                    !MessageDialog.Confirm(owner, "Edit", "This looks like a binary file. Saving it as text may damage it. Open anyway?", "Open")) return;
                window.Load(bytes);
            }
            window.UpdateStatus();
            window.Show();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MessageDialog.Show(owner, "Edit", e.Message, ["OK"]);
        }
    }

    private void Load(byte[] bytes)
    {
        // The whole file is checked: a single byte that is not UTF-8 means another encoding, and must not be lost.
        _encoding = TextEncoding.Detect(bytes);
        int mark = _encoding.GetPreamble() is { Length: > 0 } preamble && bytes.AsSpan().StartsWith(preamble) ? preamble.Length : 0;
        if (mark == 0 && _encoding.CodePage == 1200) _encoding = new UnicodeEncoding(false, false);
        if (mark == 0 && _encoding.CodePage == 1201) _encoding = new UnicodeEncoding(true, false);
        string text = _encoding.GetString(bytes, mark, bytes.Length - mark);
        _losesBytes = !_encoding.GetBytes(text).AsSpan().SequenceEqual(bytes.AsSpan(mark));
        int crlf = text.AsSpan().Count("\r\n"), lf = text.AsSpan().Count('\n') - crlf, cr = text.AsSpan().Count('\r') - crlf;
        _lineEnd = (crlf, lf, cr) switch { (_, 0, 0) => "\r\n", (0, _, 0) => "\n", (0, 0, _) => "\r", _ => null };
        _text.Text = WithLineEnd(text, _lineEnd is null ? null : "\r\n");
        _text.IsUndoEnabled = false; // forget loading as an undo step
        _text.IsUndoEnabled = true;
        _saved = _text.Text;
        _text.CaretIndex = 0;
    }

    private static string WithLineEnd(string text, string? lineEnd) =>
        lineEnd is null ? text : text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", lineEnd);

    private bool Save()
    {
        try
        {
            string text = _text.Text, normalized = WithLineEnd(text, _lineEnd);
            if (!_encoding.GetString(_encoding.GetBytes(normalized)).Equals(normalized, StringComparison.Ordinal))
            {
                if (!MessageDialog.Confirm(this, "Save", $"Some characters do not exist in {_encoding.WebName}. Save as UTF-8 instead?", "Save as UTF-8")) return false;
                _encoding = TextEncoding.Utf8Bom;
            }
            if (_losesBytes && !MessageDialog.Confirm(this, "Save", $"The file contains bytes that are no text in {_encoding.WebName}. Saving replaces them by \uFFFD, and they are lost. Save anyway?", "Save")) return false;
            string file = PathUtil.Extended(_path);
            if (NativeFind.Stamp(_path) is { } now && now != _stamp &&
                !MessageDialog.Confirm(this, "Save", "Another program has changed the file since it was opened. Overwrite these changes?", "Overwrite")) return false;
            if (File.Exists(file) && File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly))
            {
                if (!MessageDialog.Confirm(this, "Save", "The file is write protected. Overwrite it?", "Overwrite")) return false;
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
            Directory.CreateDirectory(PathUtil.Extended(Path.GetDirectoryName(_path)!));
            byte[] content = [.. _encoding.GetPreamble(), .. _encoding.GetBytes(normalized)];
            // Writing in place keeps permissions, links and alternate streams.
            using (var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            {
                stream.Write(content);
                stream.SetLength(content.Length);
            }
            (_saved, _losesBytes) = (text, false);
            _stamp = NativeFind.Stamp(_path);
            UpdateStatus();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MessageDialog.Show(this, "Save", e.Message, ["OK"]);
            return false;
        }
    }

    /// <summary>Asks what to do with unsaved changes. False when the window has to stay open.</summary>
    public bool CanClose()
    {
        if (!IsModified) return true;
        return MessageDialog.Show(this, "Editor", $"Save changes to {PathUtil.FileName(_path)}?", ["Save", "Don't save", "Cancel"]) switch
        {
            0 => Save(),
            1 => true,
            _ => false,
        };
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key, Keyboard.Modifiers)
        {
            case (Key.Escape, 0) when _findBar.Visibility == Visibility.Visible: _findBar.Visibility = Visibility.Collapsed; _text.Focus(); break;
            case (Key.Escape, 0) or (Key.X, ModifierKeys.Alt): Close(); break;
            case (Key.F2, 0) or (Key.S, ModifierKeys.Control): Save(); break;
            case (Key.F7, 0) or (Key.F, ModifierKeys.Control) or (Key.R, ModifierKeys.Control):
                _findBar.Visibility = Visibility.Visible;
                if (_text.SelectedText is { Length: > 0 and < 200 } selected && !selected.Contains('\n')) _find.Text = selected;
                _find.Focus();
                _find.SelectAll();
                break;
            case (Key.F3, 0): Find(false); break;
            case (Key.F3, ModifierKeys.Shift): Find(true); break;
            case (Key.Z, ModifierKeys.Control | ModifierKeys.Shift): _text.Redo(); break;
            case (Key.G, ModifierKeys.Control):
                if (int.TryParse(InputDialog.Show(this, "Go to line", "Line number:"), out int line) && _text.LineCount > 0)
                {
                    line = Math.Clamp(line - 1, 0, _text.LineCount - 1);
                    _text.CaretIndex = _text.GetCharacterIndexFromLineIndex(line);
                    _text.ScrollToLine(line);
                }
                break;
            default: return;
        }
        e.Handled = true;
    }

    // Not by the rules of a language: these overlook invisible characters, which would then be replaced too.
    private StringComparison Comparison => _case.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private bool Find(bool backward)
    {
        string what = _find.Text;
        if (what.Length == 0) return false;
        string text = _text.Text;
        int at;
        if (backward)
        {
            at = _text.SelectionStart > 0 ? text.LastIndexOf(what, _text.SelectionStart - 1, Comparison) : -1;
            if (at < 0) at = text.LastIndexOf(what, Comparison);
        }
        else
        {
            at = text.IndexOf(what, Math.Min(text.Length, _text.SelectionStart + _text.SelectionLength), Comparison);
            if (at < 0) at = text.IndexOf(what, Comparison);
        }
        _find.Foreground = at < 0 ? Brushes.Tomato : Theme.Current.WindowText;
        if (at < 0) return false;
        _text.Focus();
        _text.Select(at, what.Length);
        _text.ScrollToLine(_text.GetLineIndexFromCharacterIndex(at));
        return true;
    }

    private void ReplaceOne()
    {
        if (_find.Text.Length > 0 && _text.SelectedText.Equals(_find.Text, Comparison)) _text.SelectedText = _replace.Text;
        Find(false);
    }

    private void ReplaceAll()
    {
        if (_find.Text.Length == 0) return;
        string result = _text.Text.Replace(_find.Text, _replace.Text, Comparison);
        if (result == _text.Text) return;
        _text.SelectAll();
        _text.SelectedText = result; // one undo step
        _text.CaretIndex = 0;
    }

    private void UpdateStatus()
    {
        Title = $"{(IsModified ? "* " : "")}{PathUtil.FileName(_path)} – Editor";
        int line = _text.GetLineIndexFromCharacterIndex(_text.CaretIndex);
        int column = line < 0 ? 0 : _text.CaretIndex - _text.GetCharacterIndexFromLineIndex(line);
        _status.Text = $"{_path}    {_encoding.WebName}    {_lineEnd switch { "\n" => "LF", "\r" => "CR", null => "mixed line ends", _ => "CRLF" }}    line {Math.Max(0, line) + 1}, column {column + 1}";
    }
}
