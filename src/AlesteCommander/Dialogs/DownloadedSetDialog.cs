using System.IO;
using System.Windows;
using System.Windows.Controls;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Rename;
using AlesteCommander.Core.Settings;
using AlesteCommander.Native;

namespace AlesteCommander.Dialogs;

/// <summary>Makes a directory name of the text from the page of a downloaded set, and asks where it goes with the marked files.</summary>
public sealed class DownloadedSetDialog : DialogBase
{
    /// <param name="Files">Empty when only the directory is wanted.</param>
    public sealed record Result(string Directory, IReadOnlyList<TransferItem> Files);

    private readonly IReadOnlyList<string> _files;
    private readonly ToolSettings _settings;
    private readonly TextBox _text = Ui.Edit(), _name = Ui.Edit(), _parent = Ui.Edit();
    private readonly TextBlock _plan = Ui.Text("", 13, dim: true);
    private readonly Button _move, _create;
    private SetKind? _kind;
    private Result? _result;

    private DownloadedSetDialog(Window owner, IReadOnlyList<string> files, ToolSettings settings) : base(owner, "Downloaded set", 720)
    {
        (_files, _settings) = (files, settings);
        (_text.AcceptsReturn, _text.Height, _text.VerticalContentAlignment, _text.VerticalScrollBarVisibility) = (true, 170, VerticalAlignment.Top, ScrollBarVisibility.Auto);
        _move = Ui.Button("Move files", () => Accept(Placed()), isDefault: true);
        _create = Ui.Button("Only create directory", () => Accept([]));
        SetBody(Ui.Stack(Ui.Text("Text from the page of the set:").Margin(0, 0, 0, 6), _text,
            Ui.Form(("Directory", _name), ("Below", _parent)).Margin(0, 10, 0, 6), _plan, Ui.ButtonBar(_move, _create, Ui.Button("Cancel", Close))));
        _text.TextChanged += (_, _) => Read();
        _name.TextChanged += (_, _) => ShowPlan();
        _parent.TextChanged += (_, _) => ShowPlan();
        // Mostly the text has just been copied.
        if (Shell.GetText() is { } copied && DownloadedSet.Parse(copied) is not null) _text.Text = copied;
        ShowPlan();
        Loaded += (_, _) => _text.Focus();
    }

    /// <summary>The directories below which sets go are remembered in the settings.</summary>
    public static Result? Show(Window owner, IReadOnlyList<string> files, ToolSettings settings)
    {
        var dialog = new DownloadedSetDialog(owner, files, settings);
        dialog.ShowDialog();
        return dialog._result;
    }

    private void Read()
    {
        DownloadedSet? set = DownloadedSet.Parse(_text.Text);
        if (set is not null && set.Kind != _kind) _parent.Text = set.Kind == SetKind.VideoAndImages ? _settings.VideoAndImagesDirectory : _settings.VideoOrImagesDirectory;
        _kind = set?.Kind;
        _name.Text = set?.Name ?? "";
        ShowPlan();
    }

    private string Target => PathUtil.Combine(PathUtil.WithoutLooseEnds(_parent.Text.Trim(' ', '"')), _name.Text.Trim().TrimEnd('.', ' '));

    private IReadOnlyList<TransferItem> Placed() => _kind is { } kind ? DownloadedSet.Place(kind, _files, Target) ?? [] : [];

    private void ShowPlan()
    {
        bool ready = _kind is not null && PathUtil.IsValidName(_name.Text.Trim()) && Path.IsPathFullyQualified(_parent.Text.Trim(' ', '"'));
        var files = ready ? Placed() : [];
        (_create.IsEnabled, _move.IsEnabled) = (ready, files.Count > 0);
        _plan.Text = _kind is not { } kind ? "Paste the text with the title, the site or model, and the date."
            : !ready ? "Enter a valid name and the full path of the directory above it."
            : files.Count == 0 ? $"To move the files too, mark {DownloadedSet.Expected(kind)} in the panel first."
            : string.Join("\n", files.Select(f => $"{PathUtil.FileName(f.Source)}  →  {PathUtil.FileName(f.Target)}"));
    }

    private void Accept(IReadOnlyList<TransferItem> files)
    {
        string parent = _parent.Text.Trim(' ', '"');
        if (_kind == SetKind.VideoAndImages) _settings.VideoAndImagesDirectory = parent;
        else _settings.VideoOrImagesDirectory = parent;
        _result = new Result(Target, files);
        Close();
    }
}
