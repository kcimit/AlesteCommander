using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;
using AlesteCommander.Core.Settings;

namespace AlesteCommander.ViewModels;

public sealed record SearchHit(FileItem Item, string Name, string Directory, string Size, string Date);

/// <summary>Find files: the criteria, the running search and what it has found.</summary>
public sealed class SearchViewModel : ObservableObject
{
    private const string Title = "Find files";

    private readonly IAppHost _host;
    private readonly IDialogs _dialogs;
    private CancellationTokenSource? _cancel;
    /// <summary>The one that has found the hits.</summary>
    private SearchEngine? _engine;
    private bool _filling;

    public SearchViewModel(IAppHost host, IDialogs dialogs, string path)
    {
        (_host, _dialogs, Path) = (host, dialogs, path);
        StartCommand = new RelayCommand(() => IsRunning ? StopAsync() : SearchAsync());
        GoToCommand = new RelayCommand(GoToAsync);
        ViewCommand = new RelayCommand(ViewAsync);
        EditCommand = new RelayCommand(EditAsync);
        ShowInPanelCommand = new RelayCommand(ShowInPanelAsync);
        SaveTemplateCommand = new RelayCommand(SaveTemplate);
        DeleteTemplateCommand = new RelayCommand(DeleteTemplate);
        FillTemplates(0);
    }

    public string Path { get; set => Set(ref field, value); }
    public string Mask { get; set => Set(ref field, value); } = "*";
    public string ExcludeFiles { get; set => Set(ref field, value); } = "";
    public string ExcludeDirectories { get; set => Set(ref field, value); } = "";
    public bool PartialNames { get; set => Set(ref field, value); } = true;
    public bool NameIsRegex { get; set => Set(ref field, value); }
    public bool FindDirectories { get; set => Set(ref field, value); } = true;
    /// <summary>Index: everything, only this directory, one level …</summary>
    public int Depth { get; set => Set(ref field, value); }

    public string Text { get; set => Set(ref field, value); } = "";
    public bool CaseSensitive { get; set => Set(ref field, value); }
    public bool TextIsRegex { get; set => Set(ref field, value); }
    public bool NotContaining { get; set => Set(ref field, value); }

    public string Age { get; set => Set(ref field, value); } = "";
    public AgeUnit AgeUnit { get; set => Set(ref field, value); } = AgeUnit.Days;
    public DateTime? DateFrom { get; set => Set(ref field, value); }
    public DateTime? DateTo { get; set => Set(ref field, value); }
    public string SizeFrom { get; set => Set(ref field, value); } = "";
    public string SizeTo { get; set => Set(ref field, value); } = "";
    /// <summary>Index: bytes, KB, MB, GB.</summary>
    public int SizeUnit { get; set => Set(ref field, value); } = 2;

    public IReadOnlyList<string> Templates { get; private set => Set(ref field, value); } = [];
    /// <summary>Index into Templates. The first one is "none".</summary>
    public int SelectedTemplate
    {
        get;
        set { if (Set(ref field, value) && !_filling && Chosen is >= 0 and var chosen) Load(_host.Settings.SearchTemplates[chosen]); }
    }

    private int Chosen => NamedChoice.Find(_host.Settings.SearchTemplates, t => t.Name, Templates, SelectedTemplate);

    public ObservableCollection<SearchHit> Hits { get; } = [];
    public SearchHit? Selected { get; set => Set(ref field, value); }
    public string Status { get; private set => Set(ref field, value); } = "F9 starts the search.";
    public bool IsRunning { get; private set { if (Set(ref field, value)) Notify(nameof(StartText)); } }
    public string StartText => IsRunning ? "Stop (Esc)" : "Start (F9)";

    public RelayCommand StartCommand { get; }
    public RelayCommand GoToCommand { get; }
    public RelayCommand ViewCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand ShowInPanelCommand { get; }
    public RelayCommand SaveTemplateCommand { get; }
    public RelayCommand DeleteTemplateCommand { get; }

    /// <summary>The window has done its work.</summary>
    public event Action? CloseRequested;
    /// <summary>A search has ended and found something.</summary>
    public event Action? Found;

    private SearchHit? Current => Selected ?? Hits.FirstOrDefault();

    /// <exception cref="ArgumentException">A field does not hold a number.</exception>
    public SearchQuery Build()
    {
        long? Size(string text)
        {
            if (text.Trim().Length == 0) return null;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value)) throw new ArgumentException($"Not a number: {text}");
            return (long)(value * (1L << (10 * SizeUnit)));
        }
        int? age = null;
        if (Age.Trim().Length > 0) age = int.TryParse(Age, out int parsed) ? parsed : throw new ArgumentException($"Not a whole number: {Age}");
        return new SearchQuery
        {
            StartPath = Path, Masks = Mask.Trim().Length == 0 ? "*" : Mask.Trim(), PartialNames = PartialNames, NameIsRegex = NameIsRegex, FindDirectories = FindDirectories, Depth = Depth - 1,
            Text = Text, CaseSensitive = CaseSensitive, TextIsRegex = TextIsRegex, NotContaining = NotContaining, ExcludeFiles = ExcludeFiles, ExcludeDirectories = ExcludeDirectories,
            NotOlderThan = age, NotOlderThanUnit = AgeUnit, DateFrom = DateFrom, DateTo = DateTo, SizeFrom = Size(SizeFrom), SizeTo = Size(SizeTo),
        };
    }

    /// <summary>Takes over everything but the directory.</summary>
    public void Load(SearchQuery query)
    {
        (Mask, ExcludeFiles, ExcludeDirectories, Text) = (query.Masks, query.ExcludeFiles, query.ExcludeDirectories, query.Text);
        (PartialNames, NameIsRegex, FindDirectories) = (query.PartialNames, query.NameIsRegex, query.FindDirectories);
        (CaseSensitive, TextIsRegex, NotContaining) = (query.CaseSensitive, query.TextIsRegex, query.NotContaining);
        Depth = Math.Clamp(query.Depth + 1, 0, 4);
        (Age, AgeUnit) = (query.NotOlderThan?.ToString() ?? "", query.NotOlderThanUnit);
        (DateFrom, DateTo) = (query.DateFrom, query.DateTo);
        (SizeUnit, SizeFrom, SizeTo) = (0, query.SizeFrom?.ToString() ?? "", query.SizeTo?.ToString() ?? "");
    }

    private void FillTemplates(int selected)
    {
        _filling = true; // the criteria stay as they are
        Templates = NamedChoice.Names(_host.Settings.SearchTemplates, t => t.Name);
        SelectedTemplate = selected;
        _filling = false;
        Notify(nameof(SelectedTemplate)); // the new list has made the window forget it
    }

    /// <summary>Another window may have saved or deleted templates in the meantime.</summary>
    public void RenewTemplates()
    {
        var names = NamedChoice.Names(_host.Settings.SearchTemplates, t => t.Name);
        if (!names.SequenceEqual(Templates)) FillTemplates(Math.Max(0, names.IndexOf(Templates[SelectedTemplate])));
    }

    private void SaveTemplate()
    {
        try
        {
            SearchQuery query = Build() with { StartPath = "" };
            if (_dialogs.Ask("Save template", "Name:") is not { Length: > 0 } name) return;
            var templates = _host.Settings.SearchTemplates;
            templates.RemoveAll(t => t.Name == name);
            templates.Add(query with { Name = name });
            _host.SaveSettings();
            FillTemplates(templates.Count);
        }
        catch (ArgumentException e) { _dialogs.Message(Title, e.Message); }
    }

    private void DeleteTemplate()
    {
        if (SelectedTemplate <= 0) return;
        if (Chosen is >= 0 and var chosen)
        {
            _host.Settings.SearchTemplates.RemoveAt(chosen);
            _host.SaveSettings();
        }
        FillTemplates(0);
    }

    /// <summary>Ends a running search. What it has found stays.</summary>
    public void Stop() => _cancel?.Cancel();

    private Task StopAsync()
    {
        Stop();
        return Task.CompletedTask;
    }

    public async Task SearchAsync()
    {
        if (IsRunning) return;
        SearchEngine engine;
        try { engine = new SearchEngine(Build(), _host.ActiveDirectory.Path); }
        catch (ArgumentException e) { _dialogs.Message(Title, e.Message); return; }
        if (Path.Trim(' ', '"', ';').Length == 0) { _dialogs.Message(Title, "Enter the directory to search in."); return; }
        SessionState.Remember(_host.Session.MaskHistory, Mask);
        SessionState.Remember(_host.Session.SearchTextHistory, Text);
        Hits.Clear();
        _engine = engine;
        _cancel = new CancellationTokenSource();
        IsRunning = true;
        long started = Environment.TickCount64;
        string end = "", slow = "";
        try
        {
            Task run = engine.RunAsync(_cancel.Token);
            while (await Task.WhenAny(run, Task.Delay(60)) != run) Drain(engine);
            await run;
        }
        catch (OperationCanceledException) { end = "Stopped. "; }
        catch (RegexMatchTimeoutException e) { (end, slow) = ("Stopped. ", e.Message); }
        finally
        {
            _cancel = null;
            IsRunning = false;
        }
        while (!engine.Results.IsEmpty) Drain(engine);
        Status = $"{end}{Hits.Count:N0} found, {engine.Scanned:N0} checked in {(Environment.TickCount64 - started) / 1000.0:0.0} s";
        if (Hits.Count > 0) Found?.Invoke();
        if (slow.Length > 0) _dialogs.Message(Title, slow);
        if (!engine.Problems.IsEmpty) _dialogs.Message(Title, string.Join("\n", engine.Problems));
    }

    /// <summary>Takes a limited number of results, so that the window stays responsive.</summary>
    private void Drain(SearchEngine engine)
    {
        BehaviorSettings format = _host.Settings.Behavior;
        for (int i = 0; i < 1500 && engine.Results.TryDequeue(out FileItem? item); i++)
            Hits.Add(new SearchHit(item, item.Name, (DeviceFiles.IsPath(item.FullPath) ? PathUtil.Parent(item.FullPath) : System.IO.Path.GetDirectoryName(item.FullPath)) ?? "", format.SizeText(item), format.DateText(item)));
        Status = $"{Hits.Count:N0} found, {engine.Scanned:N0} checked   {engine.CurrentDirectory}";
    }

    private async Task GoToAsync()
    {
        if (Current is not { } hit) return;
        CloseRequested?.Invoke();
        await _host.GoToAsync(hit.Directory, hit.Name);
    }

    private Task EditAsync()
    {
        if (Current is not { Item.IsDirectory: false } hit) return Task.CompletedTask;
        if (!DeviceFiles.IsPath(hit.Item.FullPath)) return _host.EditFileAsync(hit.Item.FullPath);
        _dialogs.Message(Title, "Files on phones and cameras cannot be edited. Copy the file to a drive first.");
        return Task.CompletedTask;
    }

    private async Task ViewAsync()
    {
        if (Current is not { Item.IsDirectory: false } hit) return;
        if (DeviceFiles.IsPath(hit.Item.FullPath))
        {
            // Only this one, because each has to be copied first.
            if (await _host.FetchAsync(hit.Item) is { } copy) _dialogs.View([copy], 0);
            return;
        }
        var files = Hits.Where(h => !h.Item.IsDirectory).Select(h => h.Item.FullPath).ToList();
        _dialogs.View(files, files.IndexOf(hit.Item.FullPath));
    }

    private async Task ShowInPanelAsync()
    {
        if (Hits.Count == 0 || _engine?.StartDirectory is not { } origin) return;
        var items = Hits.Select(h => h.Item).ToList();
        CloseRequested?.Invoke();
        await _host.ShowResultsAsync(items, origin);
    }
}
