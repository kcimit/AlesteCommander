using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AlesteCommander.Core.Archives;
using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Rename;
using AlesteCommander.Core.Scripting;
using AlesteCommander.Core.Settings;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;

namespace AlesteCommander.Panels;

/// <summary>One side of the window: drives, tabs, path and the file list. All disk access happens off the UI thread.</summary>
public partial class FilePanel : UserControl
{
    private readonly DispatcherTimer _watchDelay;
    private readonly DispatcherTimer _aging;
    private FileSystemWatcher? _watcher;
    private int _watchRound;
    private bool _ended;
    private CancellationTokenSource? _loading;
    /// <summary>What runs now leads to another directory and is no refresh.</summary>
    private bool _navigating;
    private long _lastLoadCost;
    private bool _isActive;
    private bool _filterMode;
    private bool _updatingBar;

    public FilePanel()
    {
        InitializeComponent();
        _watchDelay = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _watchDelay.Tick += async (_, _) => { _watchDelay.Stop(); await RefreshAsync(isQuiet: DeviceFiles.IsPath(Tab.Path)); };
        // Rows lose their "new file" color with time.
        _aging = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => Recolor(), Dispatcher);

        List.Pressed += () => { CommitRename(); Activate(); };
        // The panel that was touched last is the one that F5 copies from. A click into a quick view does not count, because that belongs to the other panel.
        foreach (UIElement part in new UIElement[] { SpaceRow, Header, Bar, Tree, SearchRow, Status }) part.PreviewMouseDown += (_, _) => Activate();
        List.CursorMoved += OnCursorMoved;
        List.SelectionChanged += UpdateStatus;
        List.Activated += item => ItemActivated?.Invoke(item);
        List.ContextRequested += point => ContextRequested?.Invoke(point);
        List.DragRequested += StartDrag;
        List.ScrollChanged += UpdateBar;
        List.DragOver += OnDragOver;
        List.Drop += OnDrop;
        Header.SortRequested += SortBy;
        Header.ColumnsChanged += () => Theme.Apply(Theme.Current.Settings);
        Bar.ValueChanged += (_, e) => { if (!_updatingBar) List.ScrollTo(e.NewValue, false); };

        DriveButton.Click += (_, _) => { Activate(); DriveMenuRequested?.Invoke(); };
        NewTabButton.Click += (_, _) => { Activate(); NewTab(Tab.Path); };
        TabScroller.PreviewMouseWheel += (_, e) => { TabScroller.ScrollToHorizontalOffset(TabScroller.HorizontalOffset - e.Delta); e.Handled = true; };

        PathBar.MouseLeftButtonDown += (_, e) => { Activate(); EditPath(Tab.Path); e.Handled = true; };
        PathEdit.KeyDown += OnPathKey;
        PathEdit.LostKeyboardFocus += (_, _) => PathEdit.Visibility = Visibility.Collapsed;
        RenameEdit.PreviewKeyDown += OnRenameKey;
        RenameEdit.LostKeyboardFocus += (_, _) => CommitRename();
        SearchEdit.TextChanged += (_, _) => OnSearchText();
        SearchEdit.PreviewKeyDown += OnSearchKey;
        SearchClose.Click += (_, _) => CloseSearch(keepFilter: false);
        Tree.SelectedItemChanged += OnTreeSelected;
        Tree.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Escape) { FocusList(); e.Handled = true; } };

        Theme.Changed += OnThemeChanged;
    }

    public event Action? ActivatedByUser;
    public event Action<FileItem>? ItemActivated;
    public event Action<Point>? ContextRequested;
    public event Action? DriveMenuRequested;
    public event Action? CurrentChanged;
    public event Action<string>? PathChanged;
    /// <summary>Another location is shown. Unlike PathChanged, this also comes when only the tab changes.</summary>
    public event Action? LocationShown;
    /// <summary>Files were dropped here: paths, target directory, move.</summary>
    public event Action<string[], string, bool>? FilesDropped;
    public event Action<string>? ErrorOccurred;
    /// <summary>A drive such as "J:\" was unlocked, or can be opened although it was not available before, or the other way round.</summary>
    public event Action<string>? DriveChanged;
    /// <summary>A drive was clicked with the right button, at this place of the screen.</summary>
    public event Action<string, Point>? DriveContextRequested;

    /// <summary>Tests replace these, because they cannot lock a drive or make it slow.</summary>
    internal Func<string, CancellationToken, (long Bytes, int Files, int Directories)> MeasureDirectory { get; set; } = ListingService.Measure;
    internal Func<string, CancellationToken, Listing> ListDirectory { private get; set; } = ListingService.List;
    internal Func<string, nint, CancellationToken, Listing> ListPlace { private get; set; } = NetworkPlaces.List;
    internal Func<string, Task<bool>> UnlockDrive { private get; set; } = BitLocker.UnlockAsync;

    /// <summary>The opposite panel. Set by the window right after both exist.</summary>
    public FilePanel Other { get; set; } = null!;
    public List<PanelTab> Tabs { get; } = [];
    public PanelTab Tab { get; private set; } = new();
    public FileItem? Current => List.Current;
    public bool IsLoading => _loading is not null;

    private static BehaviorSettings Behavior => Theme.Current.Settings.Behavior;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            _isActive = value;
            List.IsActive = value;
            PathBar.SetResourceReference(Border.BackgroundProperty, value ? "Ac.ActivePath" : "Ac.Window");
            RebuildPath();
        }
    }

    /// <summary>Ends all background work. Not tied to Unloaded, which also occurs when the panels are only rearranged.</summary>
    public void Shutdown()
    {
        _ended = true;
        CancelLoading();
        foreach (PanelTab tab in Tabs) tab.StopMeasuring();
        StopWatching();
        _aging.Stop();
        Theme.Changed -= OnThemeChanged;
    }

    private void Activate()
    {
        if (!_isActive) ActivatedByUser?.Invoke();
    }

    public void FocusList() => List.Focus();

    // ---------------------------------------------------------------- navigation

    /// <summary>A load that was cancelled is no failure: the user has stopped it or is already on the way to somewhere else.</summary>
    internal enum LoadResult { Done, Failed, Cancelled }

    /// <param name="focus">Name that gets the cursor.</param>
    /// <param name="record">False when moving through the history.</param>
    public async Task<bool> NavigateAsync(string path, string? focus = null, bool record = true) => await GoToAsync(path, focus, record) == LoadResult.Done;

    /// <param name="otherwise">Opened when the path does not exist.</param>
    private async Task<LoadResult> GoToAsync(string path, string? focus, bool record, string? otherwise = null, bool isQuiet = false)
    {
        path = PathUtil.Normalize(Environment.ExpandEnvironmentVariables(path));
        string from = Tab.Path;
        // Going up puts the cursor on the directory we came from.
        focus ??= Places.EntryTo(from, path);
        if (focus is null && from.Length > 0 && PathUtil.IsInside(from, path) && !PathUtil.Same(from, path))
            focus = from[PathUtil.WithSlash(path).Length..].Split('\\')[0];

        PanelTab tab = Tab;
        nint window = Window.GetWindow(this) is { } owner ? new WindowInteropHelper(owner).Handle : 0;
        bool locked = false;
        LoadResult loaded = await LoadAsync(tab, List, focus, keepState: false, isQuiet, DeviceFiles.IsPath(path));
        if (loaded == LoadResult.Cancelled && locked && await UnlockAsync(tab, Path.GetPathRoot(path)!)) loaded = await LoadAsync(tab, List, focus, keepState: false);
        if (loaded != LoadResult.Done) return loaded;
        if (record && from.Length > 0 && !PathUtil.Same(from, tab.Path))
        {
            tab.Back.Add(from);
            if (tab.Back.Count > 100) tab.Back.RemoveAt(0);
            tab.Forward.Clear();
        }
        PathChanged?.Invoke(tab.Path);
        return LoadResult.Done;

        Listing List(CancellationToken ct)
        {
            try { return ListPlace(otherwise is null || Directory.Exists(PathUtil.Extended(path)) ? path : otherwise, window, ct); }
            catch (IOException e) when (!locked && path is [_, ':', ..] && Drives.IsLocked(e))
            {
                locked = true; // not asked twice: after that it is an error like others
                throw new OperationCanceledException();
            }
        }
    }

    /// <summary>Lets Windows ask for the password. True when the way can go on: the drive is open, and the user has not gone somewhere else meanwhile.</summary>
    private async Task<bool> UnlockAsync(PanelTab tab, string root)
    {
        string shown = tab.Path;
        if (_ended || _loading is not null || !ReferenceEquals(tab, Tab)) return false;
        Status.Text = $"{root} is locked by BitLocker. Windows asks for the password …";
        bool open = false;
        try { open = await UnlockDrive(root); }
        catch (Win32Exception e) { ErrorOccurred?.Invoke(e.Message); }
        if (_ended) return false;
        if (open) DriveChanged?.Invoke(root);
        if (_loading is not null || !ReferenceEquals(tab, Tab) || tab.Path != shown) return false;
        UpdateStatus();
        return open;
    }

    public async Task GoBackAsync(bool forward)
    {
        var (source, target) = forward ? (Tab.Forward, Tab.Back) : (Tab.Back, Tab.Forward);
        while (source.Count > 0)
        {
            string path = source[^1], from = Tab.Path;
            LoadResult loaded = await GoToAsync(path, PathUtil.IsInside(from, path) || Places.EntryTo(from, path) is not null ? null : "", record: false);
            if (loaded == LoadResult.Cancelled) return;
            // What cannot be opened any more is left out.
            source.RemoveAt(source.Count - 1);
            if (loaded == LoadResult.Failed) continue;
            target.Add(from);
            return;
        }
    }

    /// <param name="isQuiet">Nobody has asked for it, so an error only stands in the status line.</param>
    public Task RefreshAsync(bool isQuiet = false)
    {
        // Files that change in the old directory must not stop the way to the next one. If that fails, they are still shown.
        if (_navigating) { _watchDelay.Start(); return Task.CompletedTask; }
        PanelTab tab = Tab;
        if (tab.Listing?.IsFound == true) return RefreshResultsAsync(tab, isQuiet);
        if (tab.Path.Length == 0) return Task.CompletedTask;
        if (tab.Path == Places.Network) return SearchComputersAsync(tab);
        return LoadAsync(tab, ct => tab.IsFlat ? ListingService.ListFlat(tab.Path, tab.FlatRoots, null, ct) : ListDirectory(tab.Path, ct), null, keepState: true, isQuiet);
    }

    /// <summary>
    /// Refreshes and puts the cursor on a new name. The watcher sees the new name as well, and its refresh may cancel this one. The cursor then waits for that.
    /// </summary>
    public Task RefreshAsync(string nextName)
    {
        Tab.NextName = nextName;
        return RefreshAsync();
    }

    /// <summary>Adds the computers that Windows finds to those that are already shown.</summary>
    private async Task SearchComputersAsync(PanelTab tab)
    {
        Status.Text = "Looking for more computers …";
        bool more = await NetworkPlaces.SearchAsync();
        if (!ReferenceEquals(tab, Tab) || tab.Path != Places.Network || _loading is not null) return;
        if (more) await LoadAsync(tab, ct => ListingService.List(tab.Path, ct), null, keepState: true);
        else UpdateStatus();
        if (tab.View.All(i => i.IsParent)) Status.Text = @"Windows finds no computers. Click the path and enter \\computer to open one.";
    }

    private Task RefreshResultsAsync(PanelTab tab, bool isQuiet)
    {
        Listing old = tab.Listing!;
        if (old.IsFoundOnDevice)
            return LoadAsync(tab, ct =>
            {
                try { return old with { Items = [.. DeviceFiles.Renew(old.Items.FindAll(i => !i.IsParent), ct), .. old.Items.Where(i => i.IsParent)] }; }
                // Otherwise the panel would leave the results for a directory that is there.
                catch (IOException e) when (e is DirectoryNotFoundException or FileNotFoundException) { throw new IOException(e.Message, e); }
            }, null, keepState: true, isQuiet);
        return LoadAsync(tab, ct =>
        {
            var items = new List<FileItem>();
            foreach (FileItem item in old.Items)
            {
                ct.ThrowIfCancellationRequested();
                if (item.IsParent) { items.Add(item); continue; }
                if (NativeFind.Get(item.FullPath) is { } fresh)
                    items.Add(new FileItem
                    {
                        Name = item.Name, FullPath = item.FullPath, Length = fresh.Length, ModifiedUtcTicks = fresh.ModifiedUtcTicks,
                        Attributes = fresh.Attributes, ReparseTag = fresh.ReparseTag,
                    });
            }
            return old with { Items = items };
        }, null, keepState: true, isQuiet);
    }

    /// <summary>Gives search results that were renamed, or that lie in a renamed directory, their new paths. Otherwise the next refresh would drop them.</summary>
    /// <param name="replaced">The path of a file that is gone, because a renamed one has taken its place.</param>
    public void Follow(IReadOnlyList<(string From, string To)> renamed, string? replaced = null)
    {
        if (renamed.Count == 0) return;
        foreach (PanelTab tab in Tabs)
        {
            if (tab.Listing is not { Kind: LocationKind.Results } listing) continue;
            var paths = RenameEngine.Paths(renamed, listing.Items.Select(i => i.FullPath));
            var items = replaced is null ? listing.Items : listing.Items.Where(i => i.IsParent || !PathUtil.Same(i.FullPath, replaced));
            tab.Listing = listing with { Items = items.Select(i => Renamed(i, paths)).ToList() };
        }

        static FileItem Renamed(FileItem item, IReadOnlyDictionary<string, string> paths) => item.IsParent || RenameEngine.Moved(item.FullPath, paths) is not { } path || path == item.FullPath ? item : new FileItem
        {
            Name = path, FullPath = path, Length = item.Length, ModifiedUtcTicks = item.ModifiedUtcTicks, Attributes = item.Attributes, ReparseTag = item.ReparseTag,
            IsSelected = item.IsSelected, CalculatedSize = item.CalculatedSize,
        };
    }

    public Task ShowFlatAsync(IReadOnlyList<string>? roots)
    {
        PanelTab tab = Tab;
        return LoadAsync(tab, ct => ListingService.ListFlat(tab.Path, roots, null, ct), null, keepState: false);
    }

    /// <summary>Shows search results as if they were a directory.</summary>
    public Task ShowResultsAsync(IReadOnlyList<FileItem> results, string origin)
    {
        bool isDevice = DeviceFiles.IsPath(origin);
        var items = results.Select(r => isDevice ? DeviceFiles.Found(r) : new FileItem
        {
            Name = r.FullPath, FullPath = r.FullPath, Length = r.Length, ModifiedUtcTicks = r.ModifiedUtcTicks, Attributes = r.Attributes, ReparseTag = r.ReparseTag,
        }).Append(FileItem.Parent(origin, 0, 0)).ToList();
        NewTab(null);
        return LoadAsync(Tab, _ => new Listing(origin, isDevice ? LocationKind.Device : LocationKind.Results, items) { IsFoundOnDevice = isDevice }, null, keepState: false);
    }

    /// <summary>Lists in the background and swaps the result in. A newer request cancels an older one.</summary>
    internal async Task<LoadResult> LoadAsync(PanelTab tab, Func<CancellationToken, Listing> list, string? focus, bool keepState, bool isQuiet = false, bool isDevice = false)
    {
        _loading?.Cancel();
        var cancel = new CancellationTokenSource();
        _loading = cancel;
        _navigating = !keepState;
        Theme theme = Theme.Current;
        SortSpec sort = tab.Sort;
        bool natural = Behavior.NaturalSorting, directoriesFirst = Behavior.DirectoriesFirst;
        var clock = Stopwatch.StartNew();
        try
        {
            // On its own thread: several that wait for silent computers would otherwise use up those of the thread pool.
            Task<Listing> work = Task.Factory.StartNew(() =>
            {
                Listing listing = list(cancel.Token);
                FileSorter.Sort(listing.Items, sort, natural, directoriesFirst);
                theme.Colorize(listing.Items);
                return listing;
            }, cancel.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            // Only a slow directory replaces the old contents by a note; fast ones just appear.
            if (!keepState && await Task.WhenAny(work, Task.Delay(250, cancel.Token)) != work && !cancel.IsCancellationRequested)
                Status.Text = isDevice && DeviceFiles.IsReceiving ? "A file is copied to the device. Loading after that … (Esc cancels)" : "Loading … (Esc cancels)";
            // Cancelled listings may hang in a network call, so they are abandoned rather than awaited.
            Listing result = await work.WaitAsync(cancel.Token);
            if (cancel.IsCancellationRequested) return LoadResult.Cancelled;
            // A drive that has to wake up takes seconds, and meanwhile the user may have chosen another order.
            if (tab.Sort != sort) FileSorter.Sort(result.Items, tab.Sort, natural, directoriesFirst);

            _lastLoadCost = result.Took ?? clock.ElapsedMilliseconds;
            Show(tab, result, focus, keepState);
            return LoadResult.Done;
        }
        catch (OperationCanceledException)
        {
            return LoadResult.Cancelled;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            if (cancel.IsCancellationRequested) return LoadResult.Cancelled;
            if (keepState && !tab.IsFlat && e is DirectoryNotFoundException or FileNotFoundException)
            {
                // The directory was deleted while it was shown, or its computer is gone. Then the search for another one takes long, too.
                Task<string?> search = Task.Run(() => NearestExisting(tab.Path, cancel.Token));
                await Task.WhenAny(search, Task.Delay(Timeout.Infinite, cancel.Token));
                if (cancel.IsCancellationRequested) return LoadResult.Cancelled;
                if (await search is { } parent && !PathUtil.Same(parent, tab.Path))
                {
                    _loading = null;
                    return await GoToAsync(parent, null, record: false, isQuiet: isQuiet);
                }
            }
            UpdateStatus();
            (_loading, _navigating) = (null, false);
            if (isQuiet) Status.Text = e.Message.Split('\n')[0];
            else ErrorOccurred?.Invoke(e.Message);
            return LoadResult.Failed;
        }
        finally
        {
            if (ReferenceEquals(_loading, cancel)) (_loading, _navigating) = (null, false);
            cancel.Dispose();
        }
    }

    internal static string? NearestExisting(string? path, CancellationToken ct)
    {
        for (string? p = path; p is not null; p = PathUtil.Parent(p))
        {
            ct.ThrowIfCancellationRequested();
            // "This PC" is always there, also when a phone is not. A share that is lost for a moment must not lead to the list "Network".
            if (PathUtil.Same(p, Places.ThisPc) || (DeviceFiles.IsPath(p) ? DeviceFiles.IsDirectory(p, ct) : Directory.Exists(PathUtil.Extended(p)))) return p;
        }
        return null;
    }

    public bool CancelLoading()
    {
        if (_loading is null) return false;
        _loading.Cancel();
        (_loading, _navigating) = (null, false);
        UpdateStatus();
        return true;
    }

    private void Show(PanelTab tab, Listing listing, string? focus, bool keepState)
    {
        Listing? old = tab.Listing;
        bool visible = ReferenceEquals(tab, Tab);
        if (visible && keepState) SaveView(tab);
        // Whoever has scrolled away from the cursor is looking at something else, and a change in the directory must not take that away.
        bool stay = visible && keepState && old is not null && !List.IsCursorVisible;
        if (keepState && old is not null)
        {
            // Without the calculated sizes, the rows were sorted as if all directories were empty.
            if (CarryOver(old, listing) && tab.Sort.Field == SortField.Size) FileSorter.Sort(listing.Items, tab.Sort, Behavior.NaturalSorting, Behavior.DirectoriesFirst);
        }
        else
        {
            tab.StopMeasuring();
            tab.Filter = "";
            if (visible && _filterMode) CloseSearch(keepFilter: true);
        }
        if (!keepState) (tab.Offset, tab.CurrentName, tab.CurrentPath) = (0, focus ?? "", "");
        // Only now: a flat view that was cancelled or failed has changed nothing.
        (tab.IsFlat, tab.FlatRoots) = (listing.IsFlat, listing.FlatRoots);
        tab.Path = listing.Path;
        tab.Listing = listing;
        ApplyView(tab);
        if (!visible) return;

        LocationShown?.Invoke();
        string? next = keepState ? tab.NextName : null;
        ShowView(tab, stay && IndexOfCurrent(tab) >= 0);
        if (next is not null) SelectName(next);
        RebuildTabs();
        RebuildPath();
        UpdateSpace();
        if (!keepState || _watcher is null) Watch(tab);
        SyncTree();
        if (!keepState && tab.Path == Places.Network) _ = SearchComputersAsync(tab);
    }

    /// <summary>Keeps marks and calculated sizes over a refresh and lets changed rows glow. True when there were such sizes.</summary>
    private static bool CarryOver(Listing old, Listing fresh)
    {
        // An archive or a phone can hold files whose names differ only in upper and lower case. The mark of one must not go over to the other.
        var before = new Dictionary<string, FileItem>(old.Items.Count, fresh.Kind is LocationKind.Archive or LocationKind.Device ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (FileItem item in old.Items) before[item.FullPath] = item;
        bool flash = Behavior.FlashUpdatedFiles;
        long now = Environment.TickCount64;
        bool sizes = false;
        foreach (FileItem item in fresh.Items)
        {
            if (item.IsParent) continue;
            if (!before.TryGetValue(item.FullPath, out FileItem? previous)) { if (flash) item.FlashStart = now; continue; }
            item.IsSelected = previous.IsSelected;
            if (item.IsDirectory) sizes |= (item.CalculatedSize = previous.CalculatedSize) >= 0;
            item.FlashStart = flash && !item.IsDirectory && (item.Length != previous.Length || item.ModifiedUtcTicks != previous.ModifiedUtcTicks) ? now : previous.FlashStart;
        }
        return sizes;
    }

    private static void ApplyView(PanelTab tab)
    {
        if (tab.Listing is null) { tab.View = []; return; }
        bool hidden = Behavior.ShowHidden;
        string filter = tab.Filter.Trim();
        MaskSet? mask = filter.Length == 0 ? null : MaskSet.Parse(filter, partial: true);
        tab.View = hidden && mask is null
            ? tab.Listing.Items
            : tab.Listing.Items.Where(i => i.IsParent || ((hidden || !(i.IsHidden || i.IsSystem)) && (mask?.Matches(i.Name) ?? true))).ToList();
    }

    /// <summary>The row with a name. In an archive, others may differ from it only in upper and lower case.</summary>
    private static int IndexOf(PanelTab tab, string name) =>
        tab.View.FindIndex(i => i.Name == name) is >= 0 and var exact ? exact : tab.View.FindIndex(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The row that had the cursor, or -1. In the recycle bin a file that was deleted several times has as many rows of the same name,
    /// and the cursor must not go over to another of them, so the name only counts as long as the path is not known.
    /// </summary>
    private static int IndexOfCurrent(PanelTab tab)
    {
        if (tab.CurrentPath.Length == 0) return tab.CurrentName.Length == 0 ? 0 : IndexOf(tab, tab.CurrentName);
        int exact = tab.View.FindIndex(i => i.FullPath == tab.CurrentPath && i.Name == tab.CurrentName);
        return exact >= 0 ? exact : tab.View.FindIndex(i => i.FullPath.Equals(tab.CurrentPath, StringComparison.OrdinalIgnoreCase));
    }

    private void ShowView(PanelTab tab, bool stay = false)
    {
        int cursor = IndexOfCurrent(tab);
        // When the current file disappears, its neighbor takes over.
        if (cursor < 0) cursor = Math.Min(List.Cursor, tab.View.Count - 1);
        Header.Sort = tab.Sort;
        List.SetItems(tab.View, cursor, tab.Offset, stay);
        UpdateBar();
        UpdateStatus();
    }

    private void SaveView(PanelTab tab)
    {
        if (tab.Listing is null) return; // the rows still belong to another tab
        (tab.CurrentName, tab.CurrentPath) = (List.Current?.Name ?? "", List.Current?.FullPath ?? "");
        tab.Offset = List.Offset;
    }

    /// <summary>Applies changed settings or a changed filter to the rows that are already loaded.</summary>
    public void Rebuild()
    {
        SaveView(Tab);
        ApplyView(Tab);
        ShowView(Tab);
    }

    public void SortBy(SortField field)
    {
        Tab.Sort = Tab.Sort.Toggle(field);
        Resort();
    }

    public void Resort()
    {
        if (Tab.Listing is null) return;
        SaveView(Tab);
        FileSorter.Sort(Tab.Listing.Items, Tab.Sort, Behavior.NaturalSorting, Behavior.DirectoriesFirst);
        ApplyView(Tab);
        ShowView(Tab);
    }

    private void OnThemeChanged() => Recolor();

    private void Recolor()
    {
        if (Tab.Listing is null) return;
        Theme.Current.Colorize(Tab.Listing.Items);
        List.Refresh();
    }

    private void StopWatching()
    {
        _watchRound++;
        _watchDelay.Stop();
        if (_watcher is not { } old) return;
        _watcher = null;
        if (PathUtil.IsRemote(old.Path)) _ = Task.Run(old.Dispose); else old.Dispose();
    }

    private async void Watch(PanelTab tab)
    {
        StopWatching();
        if (tab.Listing?.Kind != LocationKind.Disk) return;
        int round = _watchRound;
        var (path, deep) = (tab.Path, tab.IsFlat);
        FileSystemWatcher? watcher = PathUtil.IsRemote(path) ? await Task.Run(() => CreateWatcher(path, deep, round)) : CreateWatcher(path, deep, round);
        if (round == _watchRound) _watcher = watcher;
        else watcher?.Dispose();
    }

    private FileSystemWatcher? CreateWatcher(string path, bool deep, int round)
    {
        try
        {
            var watcher = new FileSystemWatcher(PathUtil.Extended(path))
            {
                IncludeSubdirectories = deep,
                InternalBufferSize = 32768,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.Attributes,
            };
            void Changed(object sender, EventArgs e) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (round != _watchRound || _watchDelay.IsEnabled) return;
                // Directories that take long to list are refreshed less often.
                _watchDelay.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_lastLoadCost * 4, 150, 5000));
                _watchDelay.Start();
            });
            watcher.Created += Changed;
            watcher.Deleted += Changed;
            watcher.Renamed += Changed;
            watcher.Changed += Changed;
            watcher.Error += Changed;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; } // no notifications: Ctrl+R still works
    }

    // ---------------------------------------------------------------- tabs

    public void Restore(PanelSession session, string fallback)
    {
        Tabs.Clear();
        foreach (TabSession saved in session.Tabs)
            Tabs.Add(new PanelTab { Path = saved.Path, Sort = new SortSpec(saved.Sort, saved.Descending), CurrentName = saved.Current });
        if (Tabs.Count == 0) Tabs.Add(new PanelTab { Path = fallback });
        Tab = Tabs[Math.Clamp(session.ActiveTab, 0, Tabs.Count - 1)];
    }

    public PanelSession Save()
    {
        SaveView(Tab);
        var keep = Tabs.Where(t => t.Listing?.IsFound != true && t.Path.Length > 0).ToList();
        return new PanelSession
        {
            Tabs = keep.Select(t => new TabSession { Path = t.Path, Sort = t.Sort.Field, Descending = t.Sort.Descending, Current = t.CurrentName }).ToList(),
            ActiveTab = Math.Max(0, keep.IndexOf(Tab)),
        };
    }

    /// <summary>Loads the restored tab, or the nearest directory that still exists.</summary>
    public async Task StartAsync(string fallback)
    {
        RebuildTabs();
        PanelTab tab = Tab;
        string name = tab.CurrentName, wanted = tab.Path;
        // Looking for the nearest one belongs to the loading: for a computer that is switched off it takes just as long.
        Func<CancellationToken, string>[] places = [_ => wanted, ct => NearestExisting(PathUtil.Parent(wanted), ct) ?? fallback, _ => fallback];
        foreach (var place in places)
        {
            LoadResult loaded = await LoadAsync(tab, ct => ListingService.List(place(ct), ct), name, keepState: false);
            // Esc goes on with the next one. Another tab or directory that was opened in the meantime ends this.
            if (loaded == LoadResult.Done || _ended || (loaded == LoadResult.Cancelled && (_loading is not null || !ReferenceEquals(tab, Tab)))) return;
        }
    }

    public void NewTab(string? path, bool activate = true)
    {
        var tab = new PanelTab { Path = path ?? Tab.Path, Sort = Tab.Sort };
        Tabs.Insert(Tabs.IndexOf(Tab) + 1, tab);
        if (activate) SwitchTo(tab, load: path is not null);
        else RebuildTabs();
    }

    public void SwitchTo(PanelTab tab, bool load = true)
    {
        if (ReferenceEquals(tab, Tab)) return;
        CloseSearch(keepFilter: true);
        CommitRename();
        CancelLoading();
        SaveView(Tab);
        Tab = tab;
        LocationShown?.Invoke();
        RebuildTabs();
        if (tab.Listing is not null)
        {
            ShowView(tab);
            RebuildPath();
            UpdateSpace();
            Watch(tab);
        }
        if (load) _ = tab.Listing is null ? StartAsync(Path.GetPathRoot(Environment.SystemDirectory)!) : RefreshAsync();
    }

    public void StepTab(int step)
    {
        if (Tabs.Count > 1) SwitchTo(Tabs[(Tabs.IndexOf(Tab) + step + Tabs.Count) % Tabs.Count]);
    }

    public void CloseTab(PanelTab tab)
    {
        if (Tabs.Count == 1) return;
        int index = Tabs.IndexOf(tab);
        if (ReferenceEquals(tab, Tab)) SwitchTo(Tabs[index == Tabs.Count - 1 ? index - 1 : index + 1]);
        Tabs.Remove(tab);
        tab.StopMeasuring();
        RebuildTabs();
    }

    public void CloseOtherTabs(PanelTab tab)
    {
        SwitchTo(tab);
        foreach (PanelTab other in Tabs) if (!ReferenceEquals(other, tab)) other.StopMeasuring();
        Tabs.RemoveAll(t => !ReferenceEquals(t, tab));
        RebuildTabs();
    }

    /// <summary>Adds a tab for a path from the command line. Call before StartAsync.</summary>
    public void NewTabFor(string path)
    {
        Tab = new PanelTab { Path = PathUtil.Full(path.Trim('"'), Environment.CurrentDirectory) };
        Tabs.Add(Tab);
    }

    private void RebuildTabs()
    {
        TabRow.Visibility = Theme.Current.Settings.ShowTabs ? Visibility.Visible : Visibility.Collapsed;
        TabStrip.Children.Clear();
        foreach (PanelTab tab in Tabs)
        {
            bool active = ReferenceEquals(tab, Tab);
            var text = new TextBlock { Text = tab.Title.Length > 32 ? tab.Title[..31] + "…" : tab.Title, VerticalAlignment = VerticalAlignment.Center, Opacity = active ? 1 : 0.75 };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Children = { text } };
            var border = new Border { Child = content, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 1, 0), MinWidth = 48, ToolTip = tab.Path, CornerRadius = new CornerRadius(4, 4, 0, 0) };
            border.SetResourceReference(Border.BackgroundProperty, active ? "Ac.Tab" : "Ac.Header");
            border.MouseDown += (_, e) =>
            {
                Activate();
                if (e.ChangedButton == MouseButton.Middle || e is { ChangedButton: MouseButton.Left, ClickCount: 2 }) CloseTab(tab);
                else if (e.ChangedButton == MouseButton.Left) SwitchTo(tab);
                FocusList();
                e.Handled = true;
            };
            if (Tabs.Count > 1)
            {
                var close = new Button
                {
                    Style = (Style)FindResource("Ac.FlatButton"), FontFamily = (FontFamily)FindResource("Ac.Icons"), FontSize = 8, Content = Ui.Glyph(0xE711), ToolTip = "Close tab",
                    Width = 16, Height = 16, Padding = new Thickness(0), Margin = new Thickness(6, 0, -6, 0), Opacity = active ? 1 : 0.6,
                };
                close.Click += (_, _) => Do(() => CloseTab(tab));
                content.Children.Add(close);
                border.ContextMenu = new ContextMenu();
                foreach (var (title, action) in new (string, Action)[] { ("Close tab", () => CloseTab(tab)), ("Close the other tabs", () => CloseOtherTabs(tab)) })
                {
                    var item = new MenuItem { Header = title };
                    item.Click += (_, _) => Do(action);
                    border.ContextMenu.Items.Add(item);
                }
            }
            TabStrip.Children.Add(border);
            if (active) border.Loaded += (_, _) => border.BringIntoView();
        }

        void Do(Action action)
        {
            Activate();
            action();
            FocusList();
        }
    }

    // ---------------------------------------------------------------- path

    private void RebuildPath()
    {
        PathSegments.Children.Clear();
        string path = Tab.Path;
        string brush = _isActive ? "Ac.ActivePathText" : "Ac.WindowText";
        if (Tab.Listing?.IsFound == true || Tab.IsFlat)
        {
            var note = new TextBlock { Text = Tab.IsFlat ? "[flat view]  " : $"[{Tab.Listing!.Items.Count - 1} results]  " };
            note.SetResourceReference(TextBlock.ForegroundProperty, brush);
            PathSegments.Children.Add(note);
        }
        // Every part of the path is a link to that directory, and the \\ of a share to the network.
        int start = PathUtil.IsUnc(path) ? 2 : 0;
        for (int i = 0; i < path.Length;)
        {
            int slash = path.IndexOf('\\', i);
            int end = i < start ? start : slash < 0 ? path.Length : slash + 1;
            string target = path[..end];
            var part = new TextBlock { Text = i == start && Places.NameOf(target.TrimEnd('\\')) is { } place ? place + (slash < 0 ? "" : "\\") : path[i..end], Cursor = Cursors.Hand };
            part.SetResourceReference(TextBlock.ForegroundProperty, brush);
            part.MouseEnter += (_, _) => part.TextDecorations = TextDecorations.Underline;
            part.MouseLeave += (_, _) => part.TextDecorations = null;
            part.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                Activate();
                FocusList();
                if (!PathUtil.Same(target, Tab.Path) || Tab.IsFlat) _ = NavigateAsync(target);
                else EditPath(Tab.Path);
            };
            PathSegments.Children.Add(part);
            i = end;
        }
    }

    public void EditPath(string text)
    {
        PathEdit.Text = text;
        PathEdit.Visibility = Visibility.Visible;
        PathEdit.Focus();
        PathEdit.CaretIndex = text.Length;
        if (text == Tab.Path) PathEdit.SelectAll();
    }

    private void OnPathKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) FocusList();
        else if (e.Key == Key.Enter)
        {
            string text = PathEdit.Text;
            FocusList();
            if (text.Trim().Length > 0) _ = NavigateAsync(PathUtil.FromInput(text, Tab.Path));
        }
        else return;
        e.Handled = true;
    }

    public async void UpdateSpace()
    {
        UpdateDetour();
        string root = PathUtil.Root(Tab.Path);
        DriveButton.Content = root.Length == 2 ? root.ToLowerInvariant().TrimEnd(':') : PathUtil.IsUnc(Tab.Path) ? PathUtil.NetworkRoot : "?";
        if (Tab.Listing is { Kind: LocationKind.Device } listing)
        {
            // Came with the listing, so that the device is not asked again.
            SpaceText.Text = listing.FreeSpace is { } space ? SizeFormat.Format(space) + " free" : " ";
            SpaceText.ToolTip = listing.FreeSpace is { } exact ? $"{SizeFormat.FormatExact(exact)} bytes free" : null;
            Gauge.Used = -1;
            return;
        }
        var (free, total) = await Task.Run(() =>
        {
            try
            {
                if (root.Length != 2) return (-1L, 0L);
                var drive = new DriveInfo(root);
                return drive.IsReady ? (drive.AvailableFreeSpace, drive.TotalSize) : (-1L, 0L);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return (-1L, 0L); }
        });
        if (root != PathUtil.Root(Tab.Path)) return;
        SpaceText.Text = free < 0 ? " " : SizeFormat.Format(free) + " free";
        SpaceText.ToolTip = free < 0 ? null : $"{SizeFormat.FormatExact(free)} of {SizeFormat.FormatExact(total)} bytes free";
        Gauge.Used = total > 0 ? 1 - (double)free / total : -1;
    }

    /// <summary>Says so when the files come through a VPN although their computer is in the own network. A slow drive looks like a slow program otherwise.</summary>
    private async void UpdateDetour()
    {
        string path = Tab.Path, root = PathUtil.Root(path);
        if (DetourText.Tag as string != root) DetourText.Visibility = Visibility.Collapsed; // that was another drive
        DetourFinding? found = Tab.Listing?.Kind is LocationKind.Disk or LocationKind.Archive && PathUtil.IsRemote(path) ? await Task.Run(() => Detour.Of(path)) : null;
        if (root != PathUtil.Root(Tab.Path)) return;
        DetourText.Tag = root;
        DetourText.Visibility = found is null ? Visibility.Collapsed : Visibility.Visible;
        if (found is null) return;
        DetourText.Text = $"  {found.Server} comes through {found.Vpn}, which can be slow";
        DetourText.ToolTip = $"A computer named {found.Server} is also in your own network, at {found.Direct}, but its files come through {found.Vpn}. That can be many times slower.\n\n"
            + $"To reach it directly, disconnect {found.Vpn}, open the directory again, and then connect {found.Vpn} again. Windows keeps the direct connection as long as it is in use.";
    }

    // ---------------------------------------------------------------- list, marks, status

    private void UpdateBar()
    {
        _updatingBar = true;
        Bar.ViewportSize = List.ActualHeight;
        Bar.LargeChange = Math.Max(1, List.ActualHeight);
        Bar.SmallChange = Theme.Current.RowHeight;
        Bar.Maximum = Math.Max(0, List.Extent - List.ActualHeight);
        Bar.Value = List.Offset;
        Bar.Visibility = Bar.Maximum > 0 ? Visibility.Visible : Visibility.Hidden;
        _updatingBar = false;
        if (RenameEdit.Visibility == Visibility.Visible) PlaceRename();
    }

    private void OnCursorMoved()
    {
        Tab.NextName = null; // whoever moves the cursor in the meantime wants it there
        UpdateStatus();
        CurrentChanged?.Invoke();
    }

    /// <summary>False in the recycle bin and the uninstaller.</summary>
    public bool HasFiles => Tab.Listing?.Kind is not (LocationKind.Bin or LocationKind.Programs);

    /// <summary>Marked items, or the one under the cursor. None where there are no files that a command could work with.</summary>
    public List<FileItem> SelectedOrCurrent() => HasFiles ? MarkedEntries() : [];

    /// <summary>The same everywhere, for the commands that know what such entries are.</summary>
    public List<FileItem> MarkedEntries()
    {
        var selected = Tab.View.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0 && Current is { IsParent: false } current) selected.Add(current);
        return selected;
    }

    public PanelContext Context()
    {
        // No other program can do anything with the paths of a phone.
        if (Tab.Listing?.Kind == LocationKind.Device) return new PanelContext(null, null, []);
        string? directory = Tab.Listing is { Kind: LocationKind.Archive, ArchiveFile: { } archive } ? Path.GetDirectoryName(archive)! : Places.IsPlace(Tab.Path) ? null : Tab.Path;
        return new PanelContext(directory, HasFiles && Current is { IsParent: false } c ? c.FullPath : null, SelectedOrCurrent().Select(i => i.FullPath).ToList());
    }

    /// <summary>For what can start anywhere and shows by itself where that is, such as a terminal.</summary>
    public string DirectoryOrHome => Context().Directory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>For files that are on their way: their marks have done their work, as in Double Commander.</summary>
    public void Unmark(IEnumerable<string> paths)
    {
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        Mark(i => i.IsSelected && set.Contains(i.FullPath), false, includeDirectories: true);
    }

    public void Mark(Func<FileItem, bool> match, bool select, bool includeDirectories = false)
    {
        foreach (FileItem item in Tab.View)
            if (!item.IsParent && (includeDirectories || !item.IsDirectory) && match(item)) item.IsSelected = select;
        MarksChanged();
    }

    public void MarksChanged()
    {
        List.Refresh();
        UpdateStatus();
    }

    public void InvertMarks()
    {
        foreach (FileItem item in Tab.View) if (!item.IsParent && !item.IsDirectory) item.IsSelected = !item.IsSelected;
        MarksChanged();
    }

    /// <summary>Insert, Space and Shift+arrows: marks rows while the cursor moves over them.</summary>
    public void MarkAndMove(int target, bool includeTarget = false)
    {
        int from = List.Cursor;
        target = Math.Clamp(target, 0, Math.Max(0, List.Count - 1));
        if (from >= Tab.View.Count) return;
        bool select = !Tab.View[from].IsSelected;
        int step = target >= from ? 1 : -1;
        for (int i = from; includeTarget || target == from ? (target - i) * step >= 0 : i != target; i += step)
            if (!Tab.View[i].IsParent) Tab.View[i].IsSelected = select;
        List.MoveCursor(target);
        UpdateStatus();
    }

    public async Task ToggleWithSizeAsync(bool moveDown)
    {
        if (Current is not { IsParent: false } item) return;
        item.IsSelected = !item.IsSelected;
        if (moveDown) List.MoveCursor(List.Cursor + 1);
        MarksChanged();
        // On a list of drives or computers, this would read all of them.
        if (item.IsSelected && item is { IsDirectory: true, CalculatedSize: FileItem.SizeUnknown } && !Places.IsPlace(Tab.Path)) await MeasureAsync([item]);
    }

    /// <summary>
    /// Calculates the sizes of the directories among the items, one after another, and returns what they contain together. Null when the tab has gone to another directory meanwhile.
    /// </summary>
    public async Task<(long Bytes, int Files, int Directories)?> MeasureAsync(IReadOnlyList<FileItem> items)
    {
        PanelTab tab = Tab;
        CancellationToken ct = tab.Measuring;
        var directories = items.Where(i => i is { IsDirectory: true, IsParent: false }).ToList();
        if (tab.Listing?.ArchiveFile is { } archive) return await MeasureInsideAsync(tab, archive, directories, ct);
        foreach (FileItem item in directories) item.CalculatedSize = FileItem.SizeWaiting;
        var sum = (Bytes: 0L, Files: 0, Directories: 0);
        foreach (FileItem item in directories)
        {
            Show(item, FileItem.SizeInWork);
            (long Bytes, int Files, int Directories) part;
            // A computer that does not answer is left behind, as with listings.
            try { part = await Task.Run(() => MeasureDirectory(item.FullPath, ct), ct).WaitAsync(ct); }
            catch (OperationCanceledException) { return null; }
            // A phone that was taken away meanwhile.
            catch (IOException) { foreach (FileItem open in directories.Where(d => d.CalculatedSize < 0)) Show(open, FileItem.SizeUnknown); throw; }
            Show(item, part.Bytes);
            sum = (sum.Bytes + part.Bytes, sum.Files + part.Files, sum.Directories + part.Directories);
        }
        return sum;

        void Show(FileItem item, long size)
        {
            item.CalculatedSize = size;
            // The list may have been refreshed in the meantime, and another tab may be in front.
            if (tab.Listing?.Items.Find(i => i.FullPath == item.FullPath) is { } shown) shown.CalculatedSize = size;
            MarksChanged();
        }
    }

    private async Task<(long Bytes, int Files, int Directories)?> MeasureInsideAsync(PanelTab tab, string archive, List<FileItem> directories, CancellationToken ct)
    {
        var paths = directories.Select(i => i.InnerPath!).ToHashSet();
        Show(_ => FileItem.SizeInWork);
        try
        {
            var parts = await Task.Run(() => ListingService.MeasureInside(archive, paths, ct), ct).WaitAsync(ct);
            Show(path => parts[path].Bytes);
            return (parts.Values.Sum(p => p.Bytes), parts.Values.Sum(p => p.Files), parts.Values.Sum(p => p.Directories));
        }
        catch (OperationCanceledException) { return null; }
        // The archive can be gone or half written by now.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Show(_ => FileItem.SizeUnknown); throw; }

        void Show(Func<string, long> size)
        {
            // The list may have been refreshed in the meantime, and another tab may be in front.
            foreach (FileItem item in directories.Concat(tab.Listing?.Items.Where(i => i.InnerPath is { } path && paths.Contains(path)) ?? [])) item.CalculatedSize = size(item.InnerPath!);
            MarksChanged();
        }
    }

    public void UpdateStatus()
    {
        long selectedSize = 0, totalSize = 0;
        int files = 0, folders = 0, selectedFiles = 0, selectedFolders = 0;
        foreach (FileItem item in Tab.View)
        {
            if (item.IsParent) continue;
            totalSize += item.EffectiveSize;
            if (item.IsDirectory) folders++; else files++;
            if (!item.IsSelected) continue;
            selectedSize += item.EffectiveSize;
            if (item.IsDirectory) selectedFolders++; else selectedFiles++;
        }
        Status.Text = $"Selected: {SizeFormat.Format(selectedSize)} of {SizeFormat.Format(totalSize)}, files: {selectedFiles} of {files}, folders: {selectedFolders} of {folders}"
            + (Tab.Filter.Length > 0 ? $"   [filter: {Tab.Filter}]" : "")
            + Tab.Listing?.Kind switch { LocationKind.Bin => "   Enter: restore, F3: view, F8: delete for good", LocationKind.Programs => "   Enter: uninstall, F3: details", _ => "" };
        Status.Visibility = Theme.Current.Settings.ShowStatusBar ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- quick search and filter

    public void OpenSearch(bool filter, string initial)
    {
        _filterMode = filter;
        SearchLabel.Text = filter ? "Filter" : "Search";
        SearchRow.Visibility = Visibility.Visible;
        SearchEdit.Text = filter && initial.Length == 0 ? Tab.Filter : initial;
        SearchEdit.Focus();
        SearchEdit.CaretIndex = SearchEdit.Text.Length;
    }

    private void CloseSearch(bool keepFilter)
    {
        if (SearchRow.Visibility != Visibility.Visible) return;
        bool hadFocus = SearchEdit.IsKeyboardFocused;
        SearchRow.Visibility = Visibility.Collapsed;
        if (_filterMode && !keepFilter && Tab.Filter.Length > 0) { Tab.Filter = ""; Rebuild(); }
        _filterMode = false;
        SearchEdit.ClearValue(ForegroundProperty);
        if (hadFocus) FocusList();
    }

    public bool ClearFilter()
    {
        if (Tab.Filter.Length == 0) return false;
        Tab.Filter = "";
        SearchRow.Visibility = Visibility.Collapsed;
        Rebuild();
        return true;
    }

    private void OnSearchText()
    {
        if (SearchRow.Visibility != Visibility.Visible) return;
        if (_filterMode)
        {
            if (Tab.Filter == SearchEdit.Text) return;
            Tab.Filter = SearchEdit.Text;
            Rebuild();
        }
        else FindNext(0, includeCurrent: true);
    }

    /// <summary>Names that start with the text; with wildcards it is a mask.</summary>
    private void FindNext(int direction, bool includeCurrent)
    {
        string text = SearchEdit.Text;
        if (text.Length == 0 || Tab.View.Count == 0) return;
        MaskSet mask = MaskSet.Parse(text + (text.EndsWith('*') ? "" : "*"));
        int step = direction < 0 ? -1 : 1, count = Tab.View.Count;
        for (int i = includeCurrent ? 0 : 1; i <= count; i++)
        {
            int index = ((List.Cursor + i * step) % count + count) % count;
            if (Tab.View[index].IsParent || !mask.Matches(Tab.View[index].Name)) continue;
            List.MoveCursor(index);
            SearchEdit.ClearValue(ForegroundProperty);
            return;
        }
        SearchEdit.Foreground = Brushes.Tomato;
    }

    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: CloseSearch(keepFilter: false); break;
            case Key.Enter when _filterMode: FocusList(); break;
            case Key.Enter:
                CloseSearch(keepFilter: true);
                if (Current is { } item) ItemActivated?.Invoke(item);
                break;
            case Key.Down when _filterMode: FocusList(); break;
            case Key.Down: FindNext(1, false); break;
            case Key.Up: FindNext(-1, false); break;
            case Key.Tab: CloseSearch(keepFilter: true); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---------------------------------------------------------------- rename in place

    private FileItem? _renaming;

    public void BeginRename()
    {
        if (Current is not { IsParent: false } item || !HasFiles || Tab.Listing?.Kind is LocationKind.Archive or LocationKind.Server or LocationKind.Device) return;
        _renaming = item;
        RenameEdit.FontFamily = new FontFamily(Theme.Current.Settings.FontFamily);
        RenameEdit.FontSize = Theme.Current.Settings.FontSize * 0.9;
        RenameEdit.Text = PathUtil.FileName(item.FullPath);
        PlaceRename();
        RenameEdit.Visibility = Visibility.Visible;
        RenameEdit.Focus();
        SelectStem();
    }

    private void SelectStem()
    {
        int dot = _renaming!.IsDirectory ? -1 : RenameEdit.Text.LastIndexOf('.');
        RenameEdit.Select(0, dot > 0 ? dot : RenameEdit.Text.Length);
    }

    private void PlaceRename()
    {
        Rect bounds = List.NameBounds(List.Cursor);
        Canvas.SetLeft(RenameEdit, bounds.X);
        Canvas.SetTop(RenameEdit, bounds.Y);
        RenameEdit.Width = Math.Max(60, bounds.Width);
        RenameEdit.Height = bounds.Height;
    }

    private void OnRenameKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: _renaming = null; RenameEdit.Visibility = Visibility.Collapsed; FocusList(); break;
            case Key.Enter: FocusList(); break; // losing the focus commits
            case Key.F2 when RenameEdit.SelectionLength == RenameEdit.Text.Length: SelectStem(); break;
            case Key.F2: RenameEdit.SelectAll(); break;
            default: return;
        }
        e.Handled = true;
    }

    private async void CommitRename()
    {
        if (_renaming is not { } item) return;
        _renaming = null;
        RenameEdit.Visibility = Visibility.Collapsed;
        await RenameAsync(item, RenameEdit.Text.Trim());
    }

    /// <summary>When another file has the name already, the user can replace that one or choose another name.</summary>
    public async Task RenameAsync(FileItem item, string name)
    {
        try
        {
            string target;
            FileItem? old;
            while (true)
            {
                if (name == PathUtil.FileName(item.FullPath)) return;
                if (name.Length > LongNames.Most) throw new IOException(LongNames.ForWindows(name));
                if (!PathUtil.IsValidName(name)) throw new IOException($"\"{name}\" is not a valid file name.");
                target = Path.Combine(Path.GetDirectoryName(item.FullPath)!, name);
                FileItem source = item;
                (old, source) = await Task.Run(() => PathUtil.Same(item.FullPath, target) || NativeFind.Get(target) is not { } there ? (null, item) : (there, RenameEngine.MayReplace(item, there)));
                if (old is null) break;
                var (choice, other) = ConflictDialog.Show(Window.GetWindow(this), new Conflict(source, old), isOnly: true);
                if (choice == ConflictChoice.Overwrite) break;
                if (choice != ConflictChoice.Rename) return;
                name = other ?? "";
            }
            await Task.Run(() => RenameEngine.Rename(item, target, old));
            // In search results and in the flat view, the name in the list is a path.
            string shown = item.Name[..^PathUtil.FileName(item.FullPath).Length] + name;
            if (ReferenceEquals(Current, item)) (Tab.CurrentName, Tab.CurrentPath) = (shown, target);
            Follow([(item.FullPath, target)], old?.FullPath);
            Other.Follow([(item.FullPath, target)], old?.FullPath);
            await Task.WhenAll(RefreshAsync(shown), Other.Tab.Listing?.Kind == LocationKind.Results ? Other.RefreshAsync() : Task.CompletedTask);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorOccurred?.Invoke(LongNames.Explain(e, name));
        }
    }

    public bool SelectName(string name)
    {
        int index = IndexOf(Tab, name);
        if (index >= 0) List.MoveCursor(index);
        return index >= 0;
    }

    // ---------------------------------------------------------------- drag and drop

    private void StartDrag()
    {
        if (Tab.Listing?.Kind is LocationKind.Archive or LocationKind.Server or LocationKind.Device) return;
        string[] paths = SelectedOrCurrent().Select(i => i.FullPath).ToArray();
        if (paths.Length == 0) return;
        var data = new DataObject(DataFormats.FileDrop, paths);
        DragDrop.DoDragDrop(List, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
    }

    private string DropTarget(DragEventArgs e) =>
        List.ItemAt(e.GetPosition(List)) is { IsDirectory: true } directory ? directory.FullPath : Tab.Path;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        bool usable = e.Data.GetDataPresent(DataFormats.FileDrop) && Tab.Listing?.Kind is LocationKind.Disk or LocationKind.Archive;
        e.Effects = !usable ? DragDropEffects.None : e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey) ? DragDropEffects.Move : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        // Without this, the other program hears that the files were moved, and may delete them itself, before they are copied. When they are moved, this program does it.
        e.Effects = DragDropEffects.Copy;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        string target = DropTarget(e);
        paths = paths.Where(p => !PathUtil.Same(Path.GetDirectoryName(p) ?? "", target) && !PathUtil.Same(p, target)).ToArray();
        bool move = e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey);
        // The dialog must not open inside the drag loop of the other program.
        if (paths.Length > 0) Dispatcher.BeginInvoke(() => FilesDropped?.Invoke(paths, target, move));
    }

    // ---------------------------------------------------------------- directory tree

    private bool _syncingTree;

    public bool IsTreeVisible => Tree.Visibility == Visibility.Visible;

    public void ToggleTree()
    {
        Tree.Visibility = IsTreeVisible ? Visibility.Collapsed : Visibility.Visible;
        if (!IsTreeVisible) { FocusList(); return; }
        SyncTree();
    }

    public void FocusTree()
    {
        if (!IsTreeVisible) return;
        if (Tree.SelectedItem is TreeViewItem item) item.Focus(); else Tree.Focus();
    }

    private static TreeViewItem Node(string path, string title)
    {
        var node = new TreeViewItem { Header = title, Tag = path, Foreground = Theme.Current.Foreground, MinHeight = 0, Padding = new Thickness(2, 1, 2, 1) };
        node.Items.Add(null); // replaced by the real children when the node opens
        node.Expanded += (sender, e) => { if (ReferenceEquals(sender, e.OriginalSource)) Fill(node); };
        return node;
    }

    private static void Fill(TreeViewItem node)
    {
        if (node.Items is not [null]) return;
        node.Items.Clear();
        try
        {
            var directories = NativeFind.List((string)node.Tag).Where(i => i.IsDirectory && (Behavior.ShowHidden || !(i.IsHidden || i.IsSystem))).ToList();
            FileSorter.Sort(directories, default, Behavior.NaturalSorting);
            foreach (FileItem directory in directories) node.Items.Add(Node(directory.FullPath, directory.Name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void SyncTree()
    {
        if (!IsTreeVisible || Tab.Listing?.Kind != LocationKind.Disk) return;
        _syncingTree = true;
        string root = Path.GetPathRoot(Tab.Path) ?? "";
        if (Tree.Items.Count == 0 || !PathUtil.Same((string)((TreeViewItem)Tree.Items[0]!).Tag, root))
        {
            Tree.Items.Clear();
            Tree.Items.Add(Node(root, root));
        }
        var node = (TreeViewItem)Tree.Items[0]!;
        string rest = Tab.Path.Length > root.Length ? Tab.Path[root.Length..].Trim('\\') : "";
        foreach (string part in rest.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            node.IsExpanded = true;
            Fill(node);
            if (node.Items.OfType<TreeViewItem>().FirstOrDefault(n => PathUtil.FileName((string)n.Tag).Equals(part, StringComparison.OrdinalIgnoreCase)) is not { } child) break;
            node = child;
        }
        node.IsSelected = true;
        node.BringIntoView();
        _syncingTree = false;
    }

    private void OnTreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!_syncingTree && e.NewValue is TreeViewItem { Tag: string path } && !PathUtil.Same(path, Tab.Path)) _ = NavigateAsync(path);
    }

    // ---------------------------------------------------------------- drives and preview

    private readonly HashSet<string> _awayDrives = new(StringComparer.OrdinalIgnoreCase);

    public void ShowDrives(IReadOnlyList<(string Root, string Label, bool IsAway)> drives)
    {
        _awayDrives.Clear();
        _awayDrives.UnionWith(drives.Where(d => d.IsAway).Select(d => d.Root));
        DriveBar.Visibility = Theme.Current.Settings.ShowDriveBar ? Visibility.Visible : Visibility.Collapsed;
        DriveBar.Children.Clear();
        foreach (var (root, label, isAway) in drives)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Opacity = isAway ? Controls.FileListView.Away : 1 };
            content.Children.Add(new Image { Source = IconCache.GetDrive(root), Width = 16, Height = 16, Margin = new Thickness(0, 0, 4, 0) });
            content.Children.Add(new TextBlock { Text = root[..1].ToLowerInvariant(), VerticalAlignment = VerticalAlignment.Center });
            var button = new Button { Style = (Style)FindResource("Ac.FlatButton"), Padding = new Thickness(5, 0, 5, 0), Content = content, ToolTip = label };
            button.Click += (_, _) => { Activate(); OpenDrive(root); };
            button.MouseRightButtonUp += (_, e) => { e.Handled = true; Activate(); DriveContextRequested?.Invoke(root, button.PointToScreen(e.GetPosition(button))); };
            DriveBar.Children.Add(button);
        }
        var network = new Button { Style = (Style)FindResource("Ac.FlatButton"), Padding = new Thickness(5, 0, 5, 0), Content = PathUtil.NetworkRoot, ToolTip = "Network, recycle bin, this PC, uninstaller" };
        network.Click += (_, _) => { Activate(); OpenDrive(PathUtil.NetworkRoot); };
        DriveBar.Children.Add(network);
    }

    /// <summary>Returns to the directory that was last used on the drive.</summary>
    public void OpenDrive(string root) => _ = OpenDriveAsync(root);

    private async Task OpenDriveAsync(string root)
    {
        FocusList();
        if (PathUtil.IsNetwork(root)) { await NavigateAsync(root); return; }
        string? last = Tabs.SelectMany(t => t.Back.AsEnumerable().Reverse().Prepend(t.Path)).Concat(Other.Tabs.Select(t => t.Path))
            .FirstOrDefault(p => PathUtil.Root(p) == PathUtil.Root(root));
        bool toRoot = last is null || PathUtil.Root(Tab.Path) == PathUtil.Root(root);
        LoadResult result = toRoot ? await GoToAsync(root, null, record: true) : await GoToAsync(last!, null, record: true, otherwise: root);
        // Not every card reader and no server tells when that has changed.
        if (result != LoadResult.Cancelled && (result == LoadResult.Done) == _awayDrives.Contains(root)) DriveChanged?.Invoke(root);
    }

    /// <summary>Covers the list with a preview, or uncovers it again.</summary>
    public void SetPreview(UIElement? preview)
    {
        PreviewHost.Child = preview;
        PreviewHost.Visibility = preview is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public void RefreshLayout()
    {
        RebuildTabs();
        Rebuild();
    }

    /// <summary>True when the files of this panel live inside an archive.</summary>
    public bool IsArchive => Tab.Listing?.Kind == LocationKind.Archive;
    public bool IsWritableArchive => IsArchive && ArchivePath.IsWritable(Tab.Listing!.ArchiveFile!);

    /// <summary>Refreshes when one of the directories is shown here; used where no change notifications arrive.</summary>
    private (DeviceWriteOperation Operation, string Path, int Count)? _shownArrivals;
    private long _nextArrivals;

    /// <summary>Shows from time to time what has come to a phone or camera so far. Nothing watches the directories there.</summary>
    public async void RefreshDuring(DeviceWriteOperation operation)
    {
        // Listing can wait until a large file has arrived, and must not begin anew all the time.
        if (IsLoading || !DeviceFiles.IsPath(Tab.Path) || Tab.Listing?.IsFound == true || Environment.TickCount64 < _nextArrivals) return;
        var now = (operation, Tab.Path, operation.ArrivedIn(Tab.Path));
        if (now.Item3 == 0 || _shownArrivals == now) return;
        _shownArrivals = now;
        await RefreshAsync(isQuiet: true);
        const int pause = 3000;
        _nextArrivals = Environment.TickCount64 + Math.Max(pause, _lastLoadCost * 10);
    }

    public void RefreshIfShowing(FileOperation operation)
    {
        bool affected;
        if (Tab.Listing?.IsFoundOnDevice == true)
        {
            // To look at all of them again takes a while, so only when something on a device has changed.
            lock (operation.TouchedDirectories) affected = operation.TouchedDirectories.Any(DeviceFiles.IsPath);
            if (affected) _ = RefreshAsync(isQuiet: true);
            return;
        }
        lock (operation.TouchedDirectories) affected = Tab.IsFlat || operation.TouchedDirectories.Any(d => PathUtil.Same(d, Tab.Path) || (IsArchive && PathUtil.IsInside(Tab.Path, d)));
        if (affected || (operation is DeviceWriteOperation device && device.ArrivedIn(Tab.Path) > 0) || Tab.Listing?.Kind == LocationKind.Results || (Tab.Listing?.Kind == LocationKind.Bin && operation is DeleteOperation)) _ = RefreshAsync();
        UpdateSpace();
    }
}
