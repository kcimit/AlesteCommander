using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Scripting;

namespace AlesteCommander.ViewModels;

/// <summary>A settings page that consists of fields below each other.</summary>
public sealed record FormPage(IReadOnlyList<SettingField> Fields);

public sealed class ListEntry(Func<string> title, Func<string>? lead, Func<string>? color) : ObservableObject
{
    public string Title => title();
    /// <summary>Column in front of the title.</summary>
    public string Lead => lead?.Invoke() ?? "";
    public string? Color => color?.Invoke();

    public void Update()
    {
        Notify(nameof(Title));
        Notify(nameof(Lead));
        Notify(nameof(Color));
    }
}

/// <summary>A settings page with a list on the left and the fields of the selected entry on the right.</summary>
public abstract class ListPage : ObservableObject
{
    private int _index = -1;

    protected ListPage()
    {
        AddCommand = new RelayCommand(Add);
        RemoveCommand = new RelayCommand(Remove);
        MoveUpCommand = new RelayCommand(() => Move(-1));
        MoveDownCommand = new RelayCommand(() => Move(1));
    }

    public ObservableCollection<ListEntry> Entries { get; } = [];
    public bool HasLead { get; protected init; }
    public double ListWidth { get; init; } = 330;

    public int SelectedIndex
    {
        get => _index;
        set { if (value != _index) Select(value); }
    }

    /// <summary>The fields of the selected entry.</summary>
    public IReadOnlyList<SettingField> Editor { get; private set => Set(ref field, value); } = [];

    public RelayCommand AddCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand MoveUpCommand { get; }
    public RelayCommand MoveDownCommand { get; }

    protected void Select(int index)
    {
        _index = Math.Min(index, Entries.Count - 1);
        Editor = _index < 0 ? [] : Edit(_index);
        Notify(nameof(SelectedIndex));
    }

    protected abstract IReadOnlyList<SettingField> Edit(int index);
    protected abstract void InsertNew(int index);
    protected abstract void RemoveAt(int index);
    protected abstract void Swap(int first, int second);

    private void Add()
    {
        int at = Math.Min(Entries.Count, _index + 1);
        InsertNew(at);
        Select(at);
    }

    private void Remove()
    {
        int at = _index;
        if (at < 0) return;
        RemoveAt(at);
        Select(at);
    }

    private void Move(int step)
    {
        int from = _index, to = from + step;
        if (from < 0 || to < 0 || to >= Entries.Count) return;
        Swap(from, to);
        Select(to);
    }
}

public sealed class ListPage<T> : ListPage where T : class
{
    private readonly List<T> _items;
    private readonly Func<T> _create;
    private readonly Func<T, ListEntry> _describe;
    private readonly Func<T, Action, IReadOnlyList<SettingField>> _edit;

    /// <param name="items">The list of the draft. It is changed directly.</param>
    /// <param name="edit">Creates the fields of an entry. They call the action when its line has to be shown anew.</param>
    public ListPage(List<T> items, Func<T> create, Func<T, Action, IReadOnlyList<SettingField>> edit, Func<T, string> title, Func<T, string>? lead = null, Func<T, string>? color = null)
    {
        (_items, _create, _edit, HasLead) = (items, create, edit, lead is not null);
        _describe = item => new ListEntry(() => title(item), lead is null ? null : () => lead(item), color is null ? null : () => color(item));
        foreach (T item in items) Entries.Add(_describe(item));
        Select(0);
    }

    protected override IReadOnlyList<SettingField> Edit(int index) => _edit(_items[index], Entries[index].Update);

    protected override void InsertNew(int index)
    {
        _items.Insert(index, _create());
        Entries.Insert(index, _describe(_items[index]));
    }

    protected override void RemoveAt(int index)
    {
        _items.RemoveAt(index);
        Entries.RemoveAt(index);
    }

    protected override void Swap(int first, int second)
    {
        (_items[first], _items[second]) = (_items[second], _items[first]);
        Entries.Move(first, second);
    }
}

public sealed record ScriptLine(ScriptInfo Script, string Name, string Detail);

public sealed class ScriptsPage : ObservableObject
{
    private readonly IAppHost _host;
    private readonly IDialogs _dialogs;

    public ScriptsPage(IAppHost host, IDialogs dialogs)
    {
        (_host, _dialogs) = (host, dialogs);
        NewCommand = new RelayCommand(CreateAsync);
        EditCommand = new RelayCommand(() => Selected is { } line ? host.EditFileAsync(line.Script.Path) : Task.CompletedTask);
        OpenDirectoryCommand = new RelayCommand(() =>
        {
            Directory.CreateDirectory(host.Store.ScriptsPath);
            host.OpenExternally(host.Store.ScriptsPath);
        });
        ReloadCommand = new RelayCommand(Reload);
        Reload();
    }

    public IReadOnlyList<ScriptLine> Scripts { get; private set => Set(ref field, value); } = [];
    public ScriptLine? Selected { get; set => Set(ref field, value); }

    public RelayCommand NewCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand OpenDirectoryCommand { get; }
    public RelayCommand ReloadCommand { get; }

    private void Reload()
    {
        _host.RegisterScripts();
        Scripts = ScriptInfo.Load(_host.Store.ScriptsPath).Select(s => new ScriptLine(s, s.Name, s.Description.Length > 0 ? s.Description : PathUtil.FileName(s.Path))).ToList();
    }

    private async Task CreateAsync()
    {
        if (_dialogs.Ask("New script", "Name:") is not { Length: > 0 } name || !PathUtil.IsValidName(name)) return;
        Directory.CreateDirectory(_host.Store.ScriptsPath);
        string path = Path.Combine(_host.Store.ScriptsPath, name + ".ps1");
        if (!File.Exists(path))
            File.WriteAllText(path, $"# name: {name}\r\n# description: \r\n\r\n$panel = Get-AcPanel\r\nforeach ($file in $panel.Selected) {{\r\n    Write-Output $file\r\n}}\r\n", new UTF8Encoding(true));
        Reload();
        await _host.EditFileAsync(path);
    }
}
