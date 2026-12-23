using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using AlesteCommander.Commands;
using AlesteCommander.Controls;
using AlesteCommander.Core.Archives;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Scripting;
using AlesteCommander.Core.Settings;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;
using AlesteCommander.Panels;
using AlesteCommander.ViewModels;

namespace AlesteCommander;

public partial class MainWindow : Window, IAppHost
{
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "AlesteCommander", Environment.ProcessId.ToString());
    private readonly DispatcherTimer _operationTimer;
    private readonly Dictionary<FileOperation, OperationView> _operationViews = [];
    private int _finishedMeanwhile;
    private readonly UiPrompts _prompts;
    private readonly IReadOnlyList<string> _startPaths;
    private bool _started;
    private ViewerControl? _quickView;
    private readonly DispatcherTimer _quickViewDelay;

    public MainWindow(SettingsStore store, IReadOnlyList<string> startPaths)
    {
        ParameterExpander.SetCommanderPath();
        Store = store;
        _startPaths = startPaths;
        bool firstRun = store.IsFirstRun;
        Settings = store.LoadSettings();
        Session = store.LoadSession();
        _prompts = new UiPrompts(this);

        RegisterCommands();
        string? imported = null;
        if (firstRun && DoubleCommanderImport.Find() is { } source)
            try { imported = DoubleCommanderImport.Apply(Settings, source, name => Commands.Find(name) is not null); }
            catch (Exception e) when (e is IOException or System.Xml.XmlException or System.Text.Json.JsonException or UnauthorizedAccessException or KeyNotFoundException or FormatException or InvalidOperationException) { }
        InstallSampleScripts();
        Theme.Apply(Settings);

        InitializeComponent();
        TaskbarItemInfo = new TaskbarItemInfo();
        Left_ = new FilePanel();
        Right_ = new FilePanel { Other = Left_ };
        Left_.Other = Right_;
        Active = Left_;
        foreach (FilePanel panel in new[] { Left_, Right_ }) Connect(panel);

        _operationTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => UpdateOperations(), Dispatcher);
        _operationTimer.Stop();
        _quickViewDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => { _quickViewDelay!.Stop(); UpdateQuickView(); }, Dispatcher);
        _quickViewDelay.Stop();
        Operations.Added += operation => Dispatcher.BeginInvoke(() => Track(operation));
        Operations.Finished += operation => Dispatcher.BeginInvoke(() => OnOperationFinished(operation));

        ApplySettings();
        RestoreWindow();
        PreviewKeyDown += OnPreviewKey;
        PreviewTextInput += OnPreviewText;
        CommandLine.PreviewKeyDown += OnCommandLineKey;
        CommandHistoryButton.Click += (_, _) => _ = RunCommandAsync("cm_ShowCmdLineHistory");
        ConsoleStop.Click += (_, _) => StopConsole();
        Loaded += async (_, _) =>
        {
            await StartAsync();
            if (store.LoadError is { } error) ShowError("The settings could not be read, so defaults are used. They replace the file only when you change a setting; a copy with the ending .bad is kept then.\n\n" + error);
            else if (imported is not null)
                WriteConsole($"Settings taken over from Double Commander: {imported}. Change anything with the settings button, Shift+F12 finds every command.", show: false);
            if (firstRun) SaveSettings();
        };
        Closing += OnClosing;
        Application.Current.SessionEnding += OnSessionEnding;
        Closed += (_, _) => { Application.Current.SessionEnding -= OnSessionEnding; Left_.Shutdown(); Right_.Shutdown(); IconCache.Changed -= _driveIcons; NetworkDrive.ReleaseAll(); };
        Activated += (_, _) =>
        {
            if (_started && Keyboard.FocusedElement is null) Active.FocusList();
            if (_copies.Count > 0) Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _ = OfferChangedCopiesAsync());
        };
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(OnWindowMessage);
    }

    public SettingsStore Store { get; }
    public AppSettings Settings { get; private set; }
    public SessionState Session { get; }
    public CommandRegistry Commands { get; } = new();
    public OperationManager Operations { get; } = new();
    public FilePanel Left_ { get; }
    public FilePanel Right_ { get; }
    public FilePanel Active { get; private set; }
    public FilePanel Inactive => Active.Other;

    (string Title, string Path) IAppHost.ActiveDirectory => (Active.Tab.Title, Active.Tab.Path);
    void IAppHost.OpenExternally(string path) => Shell.Open(path);
    Task IAppHost.ShowResultsAsync(IReadOnlyList<FileItem> items, string origin) => Active.ShowResultsAsync(items, origin);

    void IAppHost.RefreshPanels(IReadOnlyList<(string From, string To)>? renamed) => _ = RefreshPanelsAsync(renamed ?? []);

    private Task RefreshPanelsAsync(IReadOnlyList<(string From, string To)> renamed)
    {
        Left_.Follow(renamed);
        Right_.Follow(renamed);
        return Task.WhenAll(Left_.RefreshAsync(), Right_.RefreshAsync());
    }

    async Task IAppHost.GoToAsync(string directory, string name)
    {
        if (await Active.NavigateAsync(directory, name)) Active.SelectName(name);
    }

    private async Task StartAsync()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string root = Path.GetPathRoot(Environment.SystemDirectory)!;
        bool restore = Settings.Behavior.RestoreTabs;
        NetworkPlaces.Remember(Session.DirectoryHistory);
        Left_.Restore(restore ? Session.Left : new PanelSession(), home);
        Right_.Restore(restore ? Session.Right : new PanelSession(), root);
        if (_startPaths.Count > 0) Left_.NewTabFor(_startPaths[0]);
        if (_startPaths.Count > 1) Right_.NewTabFor(_startPaths[1]);
        SetActive(Session.RightActive && _startPaths.Count == 0 ? Right_ : Left_);
        Active.FocusList();
        RefreshDrives();
        // The tabs are known from here on and are saved on exit, even when a computer that does not answer holds up their contents.
        _started = true;
        await Task.WhenAll(Left_.StartAsync(root), Right_.StartAsync(root));
    }

    private void Connect(FilePanel panel)
    {
        panel.ActivatedByUser += () => SetActive(panel);
        panel.ItemActivated += item => _ = TryAsync(() => OpenItemAsync(item));
        panel.DriveMenuRequested += () => PickDrive(panel);
        panel.ContextRequested += point => ShowContextMenu(panel.List.ItemAt(point) is null, panel.List.PointToScreen(point));
        panel.ErrorOccurred += ShowError;
        panel.DriveUnlocked += root => { IconCache.ForgetDrive(root); RefreshDrives(); };
        panel.FilesDropped += (paths, target, move) => _ = TryAsync(() => TransferAsync(paths, target, move, askFirst: true));
        panel.CurrentChanged += () => { if (panel == Active && _quickView is not null) { _quickViewDelay.Stop(); _quickViewDelay.Start(); } };
        panel.PathChanged += path => SessionState.Remember(Session.DirectoryHistory, path);
        panel.LocationShown += () => { if (panel == Active) UpdatePrompt(); };
    }

    public void SetActive(FilePanel panel)
    {
        if (_quickView is not null && panel != Active) CloseQuickView();
        Active = panel;
        panel.IsActive = true;
        panel.Other.IsActive = false;
        if (panel.Other.IsKeyboardFocusWithin) panel.FocusList();
        UpdatePrompt();
    }

    private void UpdatePrompt()
    {
        CommandPrompt.Text = Active.Tab.Shown + ">";
        Title = Active.Tab.Shown; // on the taskbar there is no room for more
    }

    public void ShowError(string message) => MessageDialog.Show(this, "Aleste Commander", message, ["OK"]);

    // ---------------------------------------------------------------- layout and settings

    public void ApplySettings()
    {
        Commands.SetKeys(Settings.Hotkeys);
        BuildPanels();
        BuildToolbar();
        BuildFunctionKeys();
        Toolbar.Visibility = Settings.ShowToolbar ? Visibility.Visible : Visibility.Collapsed;
        CommandHistoryButton.ToolTip = ToolbarHint(new ToolbarItem { Kind = ToolbarKind.Command, Target = "cm_ShowCmdLineHistory" });
        CommandRow.Visibility = Settings.ShowCommandLine ? Visibility.Visible : Visibility.Collapsed;
        FunctionKeys.Visibility = Settings.ShowFunctionKeys ? Visibility.Visible : Visibility.Collapsed;
        ConsoleText.FontFamily = new FontFamily(Settings.MonoFont);
        ConsoleText.FontSize = Settings.MonoFontSize;
    }

    /// <summary>Takes over edited settings without a restart.</summary>
    public void ReplaceSettings(AppSettings settings)
    {
        Settings = settings;
        Theme.Apply(settings);
        RegisterScripts();
        ApplySettings();
        Left_.RefreshLayout();
        Right_.RefreshLayout();
        RefreshDrives();
        SaveSettings();
    }

    public void SaveSettings()
    {
        try { Store.Save(Settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowError("The settings could not be saved: " + e.Message); }
    }

    private void BuildPanels()
    {
        Panels.Children.Clear();
        Panels.ColumnDefinitions.Clear();
        Panels.RowDefinitions.Clear();
        double ratio = Math.Clamp(Session.SplitRatio, 0.1, 0.9);
        var splitter = new GridSplitter { Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Focusable = false, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        var sizes = new[] { new GridLength(ratio, GridUnitType.Star), new GridLength(5), new GridLength(1 - ratio, GridUnitType.Star) };
        UIElement[] parts = [Left_, splitter, Right_];
        for (int i = 0; i < 3; i++)
        {
            if (Settings.HorizontalPanels) { Panels.RowDefinitions.Add(new RowDefinition { Height = sizes[i] }); Grid.SetRow(parts[i], i); Grid.SetColumn(parts[i], 0); }
            else { Panels.ColumnDefinitions.Add(new ColumnDefinition { Width = sizes[i] }); Grid.SetColumn(parts[i], i); Grid.SetRow(parts[i], 0); }
            Panels.Children.Add(parts[i]);
        }
        splitter.ResizeDirection = Settings.HorizontalPanels ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        splitter.MouseDoubleClick += (_, _) => { Session.SplitRatio = 0.5; BuildPanels(); };
        splitter.DragCompleted += (_, _) => SaveSplit();
    }

    private void SaveSplit()
    {
        double first = Settings.HorizontalPanels ? Left_.ActualHeight : Left_.ActualWidth, second = Settings.HorizontalPanels ? Right_.ActualHeight : Right_.ActualWidth;
        if (first + second > 0) Session.SplitRatio = first / (first + second);
    }

    private void RestoreWindow()
    {
        Width = Math.Max(MinWidth, Session.Width);
        Height = Math.Max(MinHeight, Session.Height);
        bool visible = !double.IsNaN(Session.X) && Session.X < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 && Session.X > SystemParameters.VirtualScreenLeft - Width + 100
            && Session.Y >= SystemParameters.VirtualScreenTop && Session.Y < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50;
        if (visible) { WindowStartupLocation = WindowStartupLocation.Manual; Left = Session.X; Top = Session.Y; }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (Session.Maximized) WindowState = WindowState.Maximized;
    }

    /// <summary>What would be lost if the program ended now. Null when nothing would.</summary>
    private string? Unfinished()
    {
        var windows = Application.Current.Windows;
        if (windows.OfType<EditorWindow>().Any(w => w.IsModified) || windows.OfType<CompareWindow>().Any(w => w.Model.IsModified) || _copies.Exists(c => c.IsChanged) || Strays().Count > 0) return "Some files are not saved yet.";
        return Operations.Active.Count > 0 ? "Files are still being copied, moved or changed." : null;
    }

    /// <summary>When Windows shuts down, WPF agrees at once and closes all windows, without a question that could still keep anything.</summary>
    internal void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        nint window = new WindowInteropHelper(this).Handle;
        Shell.ShutdownBlockReasonDestroy(window); // that of the last time
        if (Unfinished() is not { } reason) return;
        e.Cancel = true;
        Shell.ShutdownBlockReasonCreate(window, reason);
        // Windows waits for this answer, so the questions come after it. One that is open already has to be answered first.
        Dispatcher.BeginInvoke(() => { if (!ComponentDispatcher.IsThreadModal) Close(); });
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // WPF closes the other windows together with this one and does not ask them.
        foreach (Window window in Application.Current.Windows.Cast<Window>().ToList())
            if ((window is EditorWindow editor && !editor.CanClose()) || (window is CompareWindow compare && !compare.Model.CanClose())) { e.Cancel = true; return; }
        if (!SaveChangedCopies() || !MayDeleteStrays()) { e.Cancel = true; return; }
        var running = Operations.Active;
        if (running.Count > 0)
        {
            if (!MessageDialog.Confirm(this, "Exit", $"{running.Count} operation(s) are still running. Cancel them and exit?", "Exit")) { e.Cancel = true; return; }
            foreach (FileOperation operation in running) operation.Cancel();
            // Cancelling removes half copied files, which needs a moment.
            Task.WaitAll(running.Select(o => o.Completion).ToArray(), 3000);
        }
        StopConsole();
        Rect bounds = RestoreBounds;
        if (!bounds.IsEmpty) (Session.X, Session.Y, Session.Width, Session.Height) = (bounds.X, bounds.Y, bounds.Width, bounds.Height);
        Session.Maximized = WindowState == WindowState.Maximized;
        if (_started)
        {
            SaveSplit();
            (Session.Left, Session.Right, Session.RightActive) = (Left_.Save(), Right_.Save(), Active == Right_);
        }
        try
        {
            Store.SaveOnExit(Settings, Session);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            if (!Directory.Exists(_temporary)) return;
            foreach (string file in Directory.EnumerateFiles(_temporary, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_temporary, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void BuildToolbar()
    {
        Toolbar.Children.Clear();
        foreach (ToolbarItem item in Settings.Toolbar)
        {
            if (item.Kind == ToolbarKind.Separator)
            {
                Toolbar.Children.Add(new Border { Width = 1, Margin = new Thickness(4, 5, 4, 5), Background = (Brush)FindResource("Ac.Line") });
                continue;
            }
            var button = new Button { Style = (Style)FindResource("Ac.FlatButton"), Padding = new Thickness(3), Margin = new Thickness(0, 0, 1, 0), Content = ToolbarIcon(item, Settings.ToolbarIconSize), ToolTip = ToolbarHint(item) };
            button.Click += (_, _) => _ = TryAsync(() => RunToolbarAsync(item));
            Toolbar.Children.Add(button);
        }
    }

    private string ToolbarHint(ToolbarItem item)
    {
        if (item.Hint.Length > 0) return item.Hint;
        string title = Commands.Find(item.Kind == ToolbarKind.Script ? "script:" + item.Target : item.Target)?.Title ?? PathUtil.FileName(item.Target);
        string keys = Commands.KeysFor(item.Target);
        return keys.Length > 0 ? $"{title}  ({keys})" : title;
    }

    private FrameworkElement ToolbarIcon(ToolbarItem item, double size)
    {
        var expander = new ParameterExpander(new PanelContext("", null, []), new PanelContext("", null, []), true);
        string file = expander.ExpandPath(item.Icon.Length > 0 ? item.Icon : item.Kind switch
        {
            ToolbarKind.Program => item.Target,
            ToolbarKind.Script => _scriptIcons.GetValueOrDefault(item.Target, ""),
            _ => "",
        });
        Image Picture(ImageSource image)
        {
            var picture = new Image { Source = image, Width = size, Height = size };
            RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
            return picture;
        }
        bool remote = PathUtil.IsRemote(file);
        if (file.Length > 0 && !remote && IconCache.LoadFile(file) is { } local) return Picture(local);
        Command? command = Commands.Find(item.Target);
        int glyph = command is { Glyph: > 0 } ? command.Glyph : item.Kind switch { ToolbarKind.Script => 0xE943, ToolbarKind.Menu => 0xE8B7, _ => 0xECAA };
        var symbol = new TextBlock
        {
            Text = Ui.Glyph(glyph), FontFamily = (FontFamily)FindResource("Ac.Icons"), FontSize = size * 0.8, Width = size, Height = size, TextAlignment = TextAlignment.Center,
            LineHeight = size, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = Theme.Brush(command?.Tint ?? "#C586C0", Colors.White),
        };
        if (!remote) return symbol;
        // The window does not wait for an icon from the network.
        var place = new ContentControl { Content = symbol, Focusable = false };
        _ = ReplaceAsync();
        return place;

        async Task ReplaceAsync()
        {
            if (await IconCache.LoadFileAsync(file) is { } image) place.Content = Picture(image);
        }
    }

    private async Task RunToolbarAsync(ToolbarItem item)
    {
        switch (item.Kind)
        {
            case ToolbarKind.Command: await RunCommandAsync(item.Target, item.Parameters); break;
            case ToolbarKind.Script: await RunCommandAsync("script:" + item.Target, item.Parameters); break;
            case ToolbarKind.Program: RunProgram(item.Target, item.Parameters, item.StartPath); break;
            case ToolbarKind.Menu:
                var entries = item.Items.Where(i => i.Kind != ToolbarKind.Separator)
                    .Select(i => new PickerItem(ToolbarHint(i), i.Hint.Length > 0 ? i.Parameters : "", Value: i, Icon: () => ToolbarIcon(i, 20))).ToList();
                if (PickerDialog.Pick(this, item.Hint, entries)?.Value is ToolbarItem chosen) await RunToolbarAsync(chosen);
                break;
        }
    }

    private void BuildFunctionKeys()
    {
        FunctionKeys.Children.Clear();
        foreach (var (key, title) in new[] { ("F3", "View"), ("F4", "Edit"), ("F5", "Copy"), ("F6", "Move"), ("F7", "Directory"), ("F8", "Delete"), ("F9", "Terminal"), ("Alt+X", "Exit") })
        {
            var button = new Button { Style = (Style)FindResource("Ac.FlatButton"), Content = $"{key} {title}", Margin = new Thickness(1, 0, 1, 0), Background = (Brush)FindResource("Ac.Header") };
            button.Click += (_, _) => { if (KeyChord.Parse(key) is { } chord) ProcessChord(chord); };
            FunctionKeys.Children.Add(button);
        }
    }

    private async void RefreshDrives()
    {
        int round = ++_driveRound;
        var asked = Drives.All().Select(d => (d.Name, Label: AskDrive(() =>
        {
            try { return d.IsReady ? d.VolumeLabel : ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
        }))).ToList();
        Task all = Task.WhenAll(asked.Select(a => a.Label));
        // The buttons are there at once. The labels are only hints, and those of silent drives come later than the others.
        ShowAll();
        bool complete = await Task.WhenAny(all, Task.Delay(DrivePatience)) == all;
        ShowAll();
        if (complete) return;
        await all;
        ShowAll();

        void ShowAll()
        {
            if (round != _driveRound) return;
            var drives = asked.Select(a => (Root: a.Name, Label: $"{a.Name.ToLowerInvariant()}  {(a.Label.IsCompletedSuccessfully ? a.Label.Result : "")}".TrimEnd())).ToList();
            Left_.ShowDrives(drives);
            Right_.ShowDrives(drives);
            // The icons arrive a moment later, those of some drives much later.
            int Icons() => drives.Count(d => IconCache.GetDrive(d.Root) is not null);
            int shown = Icons();
            IconCache.Changed -= _driveIcons;
            _driveIcons = () =>
            {
                int now = Icons();
                if (now == shown) return;
                shown = now;
                if (now == drives.Count) IconCache.Changed -= _driveIcons;
                Left_.ShowDrives(drives);
                Right_.ShowDrives(drives);
            };
            if (shown < drives.Count) IconCache.Changed += _driveIcons;
        }
    }

    /// <summary>How long the list of drives waits for a drive, in milliseconds. One whose computer is switched off needs up to a minute.</summary>
    private const int DrivePatience = 500;

    /// <summary>Every drive gets its own thread, so that a silent one holds up nothing else.</summary>
    private static Task<T> AskDrive<T>(Func<T> question) => Task.Factory.StartNew(question, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private int _driveRound;
    private Action? _driveIcons;

    private nint OnWindowMessage(nint window, int message, nint w, nint l, ref bool handled)
    {
        const int deviceChange = 0x219, deviceArrival = 0x8000, deviceRemoved = 0x8004;
        if (message == deviceChange && w is deviceArrival or deviceRemoved) Dispatcher.BeginInvoke(RefreshDrives);
        return 0;
    }

    // ---------------------------------------------------------------- keyboard

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
        ModifierKeys modifiers = Keyboard.Modifiers;
        if (_quickView?.IsFindField(e.OriginalSource) == true) return;

        bool inText = Keyboard.FocusedElement is TextBox;
        if (KeyChord.From(key, modifiers) is { } chord && !(inText && chord.BelongsToTextField) && ProcessChord(chord)) { e.Handled = true; return; }
        if (key == Key.Escape && ConsoleText.IsKeyboardFocused) { ToggleConsole(false); e.Handled = true; return; }
        if (inText || Keyboard.FocusedElement is not FileListView) return;
        // Held down a little too long, it would lead back to the panel it came from, and F5 would copy in the wrong direction.
        if (key == Key.Tab && IsHeld(e)) { e.Handled = true; return; }
        // Ctrl+Alt+letter produces no text. With the right Alt key it is AltGr, which does.
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && !Keyboard.IsKeyDown(Key.RightAlt) && KeyChord.From(key, 0) is { Key: { Length: 1 } letter })
        {
            HandleTyping(letter.ToLowerInvariant(), Settings.Behavior.TypingCtrlAlt);
            e.Handled = true;
        }
        else if (HandleListKey(key, modifiers)) e.Handled = true;
    }

    /// <summary>Whether a key was down before. When it went down in another program, such as Tab of Alt+Tab, WPF takes it for a new one, but the message of Windows knows.</summary>
    private static bool IsHeld(KeyEventArgs e) => e.IsRepeat || ((long)ComponentDispatcher.CurrentKeyboardMessage.lParam >> 30 & 1) != 0;

    /// <summary>Runs the command bound to the keys. Also the entry point for tests.</summary>
    public bool ProcessChord(KeyChord chord)
    {
        if (Commands.Lookup(chord) is not { } binding || Commands.Find(binding.Command) is null) return false;
        _ = RunCommandAsync(binding.Command, binding.Parameter);
        return true;
    }

    /// <summary>Navigation and marking, which are not configurable.</summary>
    public bool HandleListKey(Key key, ModifierKeys modifiers)
    {
        FileListView list = Active.List;
        bool shift = modifiers == ModifierKeys.Shift;
        if (modifiers != 0 && !shift) return false;
        int? target = key switch
        {
            Key.Up => list.Cursor - 1,
            Key.Down => list.Cursor + 1,
            Key.PageUp => list.Cursor - list.PageRows + 1,
            Key.PageDown => list.Cursor + list.PageRows - 1,
            Key.Home => 0,
            Key.End => list.Count - 1,
            _ => null,
        };
        if (target is { } row)
        {
            if (shift) Active.MarkAndMove(row, includeTarget: key is Key.Home or Key.End);
            else list.MoveCursor(row);
            return true;
        }
        switch (key)
        {
            case Key.Tab when !shift: SwitchPanel(); return true;
            case Key.Enter when !shift:
                if (CommandLine.Text.Trim().Length > 0) ExecuteCommandLine(false);
                else if (Active.Current is { } item) _ = TryAsync(() => OpenItemAsync(item));
                return true;
            case Key.Enter: ExecuteCommandLine(true); return true;
            case Key.Back when !shift: _ = RunCommandAsync("cm_ChangeDirToParent"); return true;
            case Key.Left when !shift && Settings.Behavior.LynxNavigation: _ = RunCommandAsync("cm_ChangeDirToParent"); return true;
            case Key.Right when !shift && Settings.Behavior.LynxNavigation:
                if (Active.HasFiles && Active.Current is { } current && (current.IsDirectory || ArchivePath.IsArchive(current.Name))) _ = TryAsync(() => OpenItemAsync(current));
                return true;
            case Key.Insert when !shift: Active.MarkAndMove(list.Cursor + 1); return true;
            case Key.Space when !shift: _ = Active.ToggleWithSizeAsync(Settings.Behavior.SpaceMovesDown); return true;
            case Key.Escape:
                if (Active.CancelLoading() || Active.ClearFilter()) return true;
                if (_quickView is not null) { CloseQuickView(); return true; }
                if (CommandLine.Text.Length > 0) { CommandLine.Clear(); return true; }
                if (ConsoleRow.Height.Value > 0) { ToggleConsole(false); return true; }
                return true;
        }
        return false;
    }

    private void OnPreviewText(object sender, TextCompositionEventArgs e)
    {
        if (Keyboard.FocusedElement is not FileListView || e.Text.Length == 0 || char.IsControl(e.Text[0]) || e.Text == " ") return;
        HandleTyping(e.Text, Settings.Behavior.Typing);
        e.Handled = true;
    }

    public void HandleTyping(string text, TypingAction action)
    {
        switch (action)
        {
            case TypingAction.QuickSearch: Active.OpenSearch(false, text); break;
            case TypingAction.QuickFilter: Active.OpenSearch(true, text); break;
            case TypingAction.CommandLine: InsertIntoCommandLine(text, space: false); break;
        }
    }

    private void SwitchPanel()
    {
        SetActive(Inactive);
        Active.FocusList();
    }

    // ---------------------------------------------------------------- running things

    public async Task RunCommandAsync(string name, string parameter = "")
    {
        if (Commands.Find(name) is not { } command) { ShowError($"Unknown command: {name}"); return; }
        if (MayRun(command)) await TryAsync(() => command.Run(parameter));
    }

    /// <summary>For everything that a key, a click or a drop starts: nobody else would notice its errors.</summary>
    private async Task TryAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException
                                      or System.Runtime.InteropServices.COMException or System.Text.RegularExpressions.RegexParseException)
        {
            ShowError(e.Message);
        }
    }

    /// <summary>For one file that does not have to be the one under the cursor.</summary>
    private ParameterExpander Expander(string path) => new(new PanelContext(Path.GetDirectoryName(path)!, path, [path]), Inactive.Context(), true);

    private ParameterExpander Expander() => new(Active.Context(), Inactive.Context(), Active == Left_);

    /// <param name="expander">Knows the files for the parameters. Without it, they are those of the panels.</param>
    public void RunProgram(string program, string parameters, string startPath, ParameterExpander? expander = null)
    {
        expander ??= Expander();
        string path = expander.ExpandPath(program).Trim('"');
        string directory = startPath.Length > 0 ? expander.Expand("%\"0" + startPath) : Active.Context().Directory ?? "";
        try
        {
            var process = Process.Start(new ProcessStartInfo(path, expander.Expand(parameters))
            {
                UseShellExecute = true, WorkingDirectory = Directory.Exists(directory) ? directory : "",
            });
            if (expander.TemporaryFiles.Count == 0 || process is null) { process?.Dispose(); return; }
            // List files are needed until the program has read them.
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => { foreach (string file in expander.TemporaryFiles) try { File.Delete(file); } catch (IOException) { } process.Dispose(); };
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            ShowError($"{path}\n\n{e.Message}");
        }
    }

    private async Task OpenItemAsync(FileItem item)
    {
        if (!item.IsParent && !Active.HasFiles)
        {
            await (item.Program is null ? RestoreAsync() : UninstallAsync());
            return;
        }
        if (Places.IsDevice(item)) { Shell.Open("explorer.exe", item.FullPath); return; }
        if (item.IsParent || item.IsDirectory)
        {
            await Active.NavigateAsync(item.FullPath);
            return;
        }
        if (item.InnerPath is not null)
        {
            if (await ExtractToOpenAsync(item) is { } extracted) Shell.Open(extracted);
            return;
        }
        if (ArchivePath.IsArchive(item.Name)) { await Active.NavigateAsync(item.FullPath); return; }
        if (PathUtil.IsMisread(item.FullPath)) { ShowError(MisreadName); return; }
        Shell.Open(item.FullPath);
    }

    private const string MisreadName = "Windows cannot handle the name \"nul\" and names that end in a dot or a space. Rename the file first.";

    /// <summary>Unpacks files for viewing or opening. The copies are removed when the program ends.</summary>
    private async Task<List<string>> ExtractTemporaryAsync(IReadOnlyList<FileItem> items)
    {
        Listing listing = Active.Tab.Listing!;
        string target = Path.Combine(_temporary, Guid.NewGuid().ToString("N")[..8]);
        var operation = new ExtractOperation(listing.ArchiveFile!, items.Select(i => i.InnerPath!).ToList(), listing.InnerPath, target) { Prompts = _prompts };
        await Operations.Start(operation);
        if (Directory.Exists(target)) foreach (string file in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)) _unpacked[file] = NativeFind.Stamp(file);
        _unpackedTo.Add(target);
        return operation.State == OperationState.Completed ? items.Select(i => operation.FileOf(i.InnerPath!)).OfType<string>().Where(File.Exists).ToList() : [];
    }

    /// <summary>A file from an archive that another program has opened.</summary>
    private sealed class OpenedCopy(string path, string archive, string directory)
    {
        public string Path => path;
        public string Archive => archive;
        public string Directory => directory;
        /// <summary>The state that the archive holds, and the one that the user did not want to put back yet.</summary>
        public (long, long)? Saved = NativeFind.Stamp(path), Declined;
        public bool IsChanged => File.Exists(path) && NativeFind.Stamp(path) != Saved;
        public override string ToString() => $"\"{PathUtil.FileName(path)}\" from \"{PathUtil.FileName(archive)}\"";
    }

    private readonly List<OpenedCopy> _copies = [];
    /// <summary>All files that were unpacked for viewing or opening, as they were then.</summary>
    private readonly Dictionary<string, (long, long)?> _unpacked = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _unpackedTo = [];
    private bool _offering;

    /// <summary>
    /// Unpacks a file for another program, which may change it. Where the copy cannot be put back, it is write protected,
    /// so that the program asks for another place.
    /// </summary>
    internal async Task<string?> ExtractToOpenAsync(FileItem item)
    {
        string archive = Active.Tab.Listing!.ArchiveFile!, directory = Path.GetDirectoryName(item.InnerPath!) ?? "";
        if (await ExtractTemporaryAsync([item]) is not [var path]) return null;
        if (ArchivePath.IsWritable(archive) && PathUtil.FileName(path) == PathUtil.FileName(item.InnerPath!)) _copies.Add(new OpenedCopy(path, archive, directory));
        else File.SetAttributes(path, FileAttributes.ReadOnly);
        return path;
    }

    private PackOperation PutBack(OpenedCopy copy) => new([copy.Path], copy.Archive, "zip", System.IO.Compression.CompressionLevel.Optimal, copy.Directory, false) { Prompts = _prompts, Policy = ConflictChoice.OverwriteAll };

    /// <summary>When the user comes back from the other program, its changes can go into the archive.</summary>
    internal async Task OfferChangedCopiesAsync()
    {
        if (_offering) return;
        _offering = true;
        try
        {
            foreach (OpenedCopy copy in _copies.Where(c => c.IsChanged).ToList())
            {
                var stamp = NativeFind.Stamp(copy.Path);
                if (stamp == copy.Declined || !IsReadable(copy.Path)) continue;
                copy.Declined = stamp;
                if (!MessageDialog.Confirm(this, "Changed file", $"{copy} was changed. Put it back into the archive?", "Put back")) continue;
                PackOperation operation = PutBack(copy);
                await Operations.Start(operation);
                if (operation is { State: OperationState.Completed, Skipped: 0 }) copy.Saved = stamp;
            }
        }
        finally { _offering = false; }

        // The other program may be in the middle of saving. There will be another occasion.
        static bool IsReadable(string path)
        {
            try { using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>The copies are deleted on exit, so this is the last occasion. False when the window has to stay open.</summary>
    private bool SaveChangedCopies()
    {
        foreach (OpenedCopy copy in _copies.Where(c => c.IsChanged).ToList())
        {
            int answer = MessageDialog.Show(this, "Exit", $"{copy} was changed, but the archive still holds the old version.", ["Put back", "Don't save", "Cancel"]);
            if (answer == 1) continue;
            if (answer != 0) return false;
            PackOperation operation = PutBack(copy);
            operation.Run();
            if (operation.State == OperationState.Failed) ShowError($"{operation.Title}: {operation.Error?.Message}");
            if (operation is not { State: OperationState.Completed, Skipped: 0 }) return false;
            copy.Saved = NativeFind.Stamp(copy.Path);
        }
        return true;
    }

    /// <summary>
    /// Files that other programs have saved beside the opened ones: "Save as" begins in that directory, which is deleted on exit.
    /// Changed copies count as well, unless they belong to an archive that can take them back.
    /// </summary>
    private List<string> Strays()
    {
        try
        {
            // The names with "~$" are those of Office for files that are open.
            return [.. _unpackedTo.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)).Where(f => !PathUtil.FileName(f).StartsWith("~$", StringComparison.Ordinal)
                && !_copies.Exists(c => PathUtil.Same(c.Path, f)) && (!_unpacked.TryGetValue(f, out var stamp) || stamp != NativeFind.Stamp(f)))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>False when the window has to stay open, so that the user can put these files into another place.</summary>
    private bool MayDeleteStrays()
    {
        var files = Strays();
        if (files.Count == 0) return true;
        string text = $"Another program has saved {(files.Count == 1 ? "this file" : "these files")} beside one that you had opened from an archive:\n\n{string.Join("\n", files.Take(8).Select(PathUtil.FileName))}"
            + (files.Count > 8 ? $"\n… and {files.Count - 8} more" : "") + "\n\nThat directory is deleted on exit. \"Show\" opens it, so that you can move them to another place.";
        int answer = MessageDialog.Show(this, "Exit", text, ["Show", "Delete", "Cancel"]);
        if (answer == 0) _ = TryAsync(() => ((IAppHost)this).GoToAsync(Path.GetDirectoryName(files[0])!, PathUtil.FileName(files[0])));
        return answer == 1;
    }

    // ---------------------------------------------------------------- operations

    private void Track(FileOperation operation)
    {
        if (!operation.IsActive) return;
        _operationViews[operation] = new OperationView(operation);
        _operationTimer.Start();
    }

    private void UpdateOperations()
    {
        foreach (var (operation, view) in _operationViews.ToList())
        {
            // Short operations finish without ever showing up.
            if (view.Parent is null && view.Age > 400 && operation.IsActive) OperationList.Children.Add(view);
            view.Update();
        }
        if (_operationViews.Count == 0) _operationTimer.Stop();
        UpdateTaskbar();
    }

    private void UpdateTaskbar()
    {
        var shown = _operationViews.Where(v => v.Value.Parent is not null).Select(v => v.Key).ToList();
        if (shown.Count == 0) _finishedMeanwhile = 0;
        (TaskbarItemInfo.ProgressState, TaskbarItemInfo.ProgressValue) = TaskbarProgress.Of(shown, _finishedMeanwhile, _prompts.IsAsking);
    }

    private void OnOperationFinished(FileOperation operation)
    {
        if (_operationViews.Remove(operation, out OperationView? view))
        {
            if (view.Parent is not null) _finishedMeanwhile++;
            OperationList.Children.Remove(view);
            UpdateTaskbar();
        }
        Left_.RefreshIfShowing(operation);
        Right_.RefreshIfShowing(operation);
        if (operation.State == OperationState.Failed) ShowError($"{operation.Title}: {operation.Error?.Message}");
        // Whoever takes the archive for complete may delete the originals.
        else if (operation is PackOperation { State: OperationState.Completed, LeftOut: { Count: > 0 } left } pack)
            ShowError($"{(left.Count == 1 ? "One file is" : $"{left.Count} files are")} not in the archive.{(pack.DeletesSources ? " Therefore no originals were deleted." : "")}\n\n"
                + string.Join("\n", left.Take(20)) + (left.Count > 20 ? $"\n… and {left.Count - 20} more" : ""));
    }

    private static string Describe(IReadOnlyList<string> paths) => paths.Count == 1 ? $"\"{PathUtil.FileName(paths[0])}\"" : $"{paths.Count} items";

    /// <summary>Copies or moves real files to a directory, or into a zip file. True when that was done to the end.</summary>
    public async Task<bool> TransferAsync(IReadOnlyList<string> paths, string target, bool move, bool askFirst, string? suggestion = null)
    {
        if (paths.Count == 0) return false;
        ConflictChoice? policy = null;
        bool queue = false, verify = Settings.Behavior.VerifyCopies;
        string text = suggestion ?? PathUtil.WithSlash(target) + "*.*";
        if (askFirst)
        {
            if (CopyDialog.Show(this, move, Describe(paths), text, verify) is not { } answer) return false;
            (text, policy, queue, verify) = (answer.Target, answer.Policy, answer.Queue, answer.Verify);
        }
        string source = Path.GetDirectoryName(paths[0]) ?? Active.Tab.Path;
        text = text.Trim(' ', '"');
        string plain = PathUtil.Full(text.EndsWith("*.*", StringComparison.Ordinal) ? text[..^3] : text, source);
        // The path of a zip file alone can also be the new name for a copy. It means the inside when a panel shows that, or the text ends like a directory.
        bool shown = new[] { Active, Inactive }.Any(p => p.IsArchive && PathUtil.Same(plain, p.Tab.Path));
        if (ArchivePath.TrySplit(plain, out string archive, out string inner)
            && (shown || (ArchivePath.IsArchive(archive) && (plain != archive || text.EndsWith('\\') || text.EndsWith("\\*.*", StringComparison.Ordinal)))))
        {
            if (!ArchivePath.IsWritable(archive)) { ShowError("Files can only be added to zip archives."); return false; }
            Unmark();
            var pack = new PackOperation(paths, archive, "zip", System.IO.Compression.CompressionLevel.Optimal, inner, move) { Prompts = _prompts, Policy = policy };
            await Operations.Start(pack, queue);
            return pack.State == OperationState.Completed;
        }
        var items = TargetPath.Resolve(paths, text, source);
        Unmark();
        var transfer = new TransferOperation(items, move) { Prompts = _prompts, Policy = policy, Verify = verify };
        await Operations.Start(transfer, queue);
        // The cursor follows a renamed file.
        if (move && items.Count == 1 && PathUtil.Same(Path.GetDirectoryName(items[0].Target) ?? "", Active.Tab.Path))
            await Active.RefreshAsync(PathUtil.FileName(items[0].Target));
        return transfer.State == OperationState.Completed;

        void Unmark()
        {
            Left_.Unmark(paths);
            Right_.Unmark(paths);
        }
    }

    // ---------------------------------------------------------------- quick view

    private void ToggleQuickView()
    {
        if (_quickView is not null) { CloseQuickView(); return; }
        _quickView = new ViewerControl();
        _quickView.FindClosed += () => Active.FocusList();
        Inactive.SetPreview(_quickView);
        UpdateQuickView();
    }

    private void CloseQuickView()
    {
        _quickViewMeasure?.Cancel();
        _quickView = null;
        Left_.SetPreview(null);
        Right_.SetPreview(null);
    }

    private CancellationTokenSource? _quickViewMeasure;

    private async void UpdateQuickView()
    {
        if (_quickView is not { } view) return;
        // Nobody waits for the size of the directory before this one.
        _quickViewMeasure?.Cancel();
        FileItem? item = Active.Current;
        // The cursor only passes by, and Windows would sign in on the computer that a link leads to.
        if (item is { IsLink: true, IsParent: false, InnerPath: null, Program: null } && !Places.IsPlace(Active.Tab.Path))
        {
            string? closed = await Task.Run(() => Links.WhyClosed(item));
            if (_quickView != view || Active.Current?.FullPath != item.FullPath) return;
            if (closed is not null) { view.Clear($"{item.Name}    {closed}"); return; }
        }
        if (item is null || item.IsParent) view.Clear("");
        else if (item.InnerPath is not null) view.Clear($"{item.Name}    press F3 to view files inside archives");
        else if (item.Program is { } program) view.Clear($"{program.Name}\n\n{program.Details}");
        // Nobody wants to wait for the size of a whole drive or computer.
        else if (Places.IsPlace(Active.Tab.Path)) view.Clear(item.Name);
        else if (item.IsDirectory)
        {
            view.Clear(item.Name);
            using var cancel = new CancellationTokenSource();
            _quickViewMeasure = cancel;
            var measure = Active.MeasureDirectory;
            try
            {
                var (bytes, files, directories) = await Task.Run(() => measure(item.FullPath, cancel.Token), cancel.Token);
                if (!cancel.IsCancellationRequested && _quickView == view && Active.Current == item) view.Clear($"{item.Name}    {SizeFormat.Format(bytes)}, {files} files, {directories} directories");
            }
            catch (OperationCanceledException) { }
            finally { if (_quickViewMeasure == cancel) _quickViewMeasure = null; }
        }
        else await view.OpenAsync(item.FullPath);
    }

    // ---------------------------------------------------------------- command line and console

    private void InsertIntoCommandLine(string text, bool space = true)
    {
        if (!Settings.ShowCommandLine) return;
        if (space) text = (text.Contains(' ') ? $"\"{text}\"" : text) + " ";
        int at = CommandLine.CaretIndex;
        CommandLine.Text = CommandLine.Text.Insert(at, text);
        CommandLine.Focus();
        CommandLine.CaretIndex = at + text.Length;
    }

    private void OnCommandLineKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when Keyboard.Modifiers is 0 or ModifierKeys.Shift: ExecuteCommandLine(Keyboard.Modifiers == ModifierKeys.Shift); break;
            case Key.Escape when CommandLine.Text.Length > 0: CommandLine.Clear(); break;
            case Key.Up when Keyboard.Modifiers == 0 && StepHistory(1): break;
            case Key.Down when Keyboard.Modifiers == 0 && StepHistory(-1): break;
            case Key.Escape or Key.Up or Key.Down or Key.Tab: Active.FocusList(); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>The entry of the history that the command line shows, and what was typed before. Only valid as long as the text is still the same.</summary>
    private int _historyAt = -1;
    private string _typed = "";

    /// <summary>Goes to an older or newer command, and in the end back to what was typed. False when there is none, so that Down leaves the command line.</summary>
    private bool StepHistory(int step)
    {
        List<string> history = Session.CommandHistory;
        if (_historyAt >= history.Count || (_historyAt >= 0 && CommandLine.Text != history[_historyAt])) _historyAt = -1;
        if (_historyAt < 0) _typed = CommandLine.Text;
        int next = Math.Min(_historyAt + step, history.Count - 1);
        if (history.Count == 0 || next < -1) return false;
        _historyAt = next;
        string text = next < 0 ? _typed : history[next];
        (CommandLine.Text, CommandLine.CaretIndex) = (text, text.Length);
        return true;
    }

    /// <summary>Enter shows the output below the panels, Shift+Enter opens a terminal window that stays open.</summary>
    private async void ExecuteCommandLine(bool terminal)
    {
        string text = CommandLine.Text.Trim();
        if (text.Length == 0) { if (terminal) _ = RunCommandAsync("cm_RunTerm"); return; }
        SessionState.Remember(Session.CommandHistory, text);
        CommandLine.Clear();
        FilePanel panel = Active;
        string? directory = panel.Context().Directory;

        string expanded = Environment.ExpandEnvironmentVariables(text).Trim('"');
        string? target = text.StartsWith("cd ", StringComparison.OrdinalIgnoreCase) ? Environment.ExpandEnvironmentVariables(text[3..]).Replace("/d ", "", StringComparison.OrdinalIgnoreCase).Trim(' ', '"')
            : text == "cd.." ? ".." : expanded.Length == 2 && expanded[1] == ':' ? expanded + "\\" : null;
        if (target is null && Path.IsPathFullyQualified(expanded) && (PathUtil.IsRemote(expanded) ? await Task.Run(() => Directory.Exists(expanded)) : Directory.Exists(expanded))) target = expanded;
        if (target is not null)
        {
            Active.FocusList(); // it may be another one since the question whether the directory exists
            if (directory is null && target == "..") _ = RunCommandAsync("cm_ChangeDirToParent");
            else _ = panel.NavigateAsync(PathUtil.Full(target, directory ?? panel.Tab.Path));
            return;
        }
        if (Commands.Find(text.Split(' ')[0]) is { } command)
        {
            _ = RunCommandAsync(command.Name, text.Contains(' ') ? text[(text.IndexOf(' ') + 1)..] : "");
            return;
        }
        if (directory is null)
        {
            // Wherever else it ran, the prompt would not tell. The text stays, for the directory that is opened next.
            ShowError($"\"{panel.Tab.Shown}\" is no directory in which a command could run. Open a directory first.");
            (CommandLine.Text, CommandLine.CaretIndex) = (text, text.Length);
            return;
        }
        if (terminal) OpenTerminal(directory, text);
        else _ = RunInConsoleAsync(text, directory);
    }

    private void OpenTerminal(string directory, string command = "")
    {
        string program = Settings.Tools.Terminal;
        if (PathUtil.IsUnc(directory) && Path.GetFileNameWithoutExtension(program).Equals("cmd", StringComparison.OrdinalIgnoreCase))
        {
            // cmd.exe cannot start in a network directory, but pushd gives it a drive letter. Nothing runs when that fails.
            command = $"pushd \"{directory}\" || (pause & exit)" + (command.Length > 0 ? " & " + command : "");
            directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        Shell.Open(program, command.Length == 0 ? null : Settings.Tools.TerminalKeepOpen.Replace("{command}", command), directory);
    }

    private Process? _consoleProcess;
    private readonly StringBuilder _consoleBuffer = new();
    private bool _consoleFlush;

    private async Task RunInConsoleAsync(string command, string directory)
    {
        if (_consoleProcess is not null) { ShowError("A command is still running. Stop it first, or use Shift+Enter to open a terminal."); return; }
        ToggleConsole(true);
        WriteConsole($"{directory}> {command}");
        // A command must never run anywhere else than in the directory that is shown.
        if (!Directory.Exists(directory)) { WriteConsole("This directory does not exist."); return; }
        try { if (PathUtil.IsUnc(directory)) directory = NetworkDrive.LocalPath(directory); }
        catch (IOException e) { WriteConsole(e.Message); return; }
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            // cmd removes the outer quotes and leaves the command as it was typed.
            Arguments = $"/d /s /c \"{command}\"", WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Core.Search.TextEncoding.Oem, StandardErrorEncoding = Core.Search.TextEncoding.Oem,
        };
        var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) WriteConsole(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) WriteConsole(e.Data); };
        try
        {
            process.Start();
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _consoleProcess = process;
            ConsoleStop.Visibility = Visibility.Visible;
            await ProcessEnd.WaitAsync(process);
            if (process.ExitCode != 0) WriteConsole($"[exit code {process.ExitCode}]");
            // What programs that are still running write later is shown as well.
            _ = process.WaitForExitAsync().ContinueWith(_ => process.Dispose(), TaskScheduler.Default);
        }
        catch (System.ComponentModel.Win32Exception e) { WriteConsole(e.Message); }
        finally
        {
            _consoleProcess = null;
            ConsoleStop.Visibility = Visibility.Collapsed;
        }
        if (Active.Tab.Listing?.Kind != LocationKind.Disk) await Active.RefreshAsync();
    }

    private void StopConsole()
    {
        try { _consoleProcess?.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _scriptCancel?.Cancel();
    }

    /// <summary>Collects output and shows it in batches, so that chatty commands do not slow down the window.</summary>
    public void WriteConsole(string line, bool show = true)
    {
        lock (_consoleBuffer)
        {
            _consoleBuffer.Append(line).Append('\n');
            if (_consoleFlush) return;
            _consoleFlush = true;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            string text;
            lock (_consoleBuffer) { text = _consoleBuffer.ToString(); _consoleBuffer.Clear(); _consoleFlush = false; }
            const int limit = 400_000;
            if (ConsoleText.Text.Length > limit) ConsoleText.Text = ConsoleText.Text[^(limit / 2)..];
            ConsoleText.AppendText(text);
            ConsoleText.ScrollToEnd();
        });
        if (show && Dispatcher.CheckAccess()) ToggleConsole(true);
    }

    private void ToggleConsole(bool show, bool full = false)
    {
        PanelsRow.Height = show && full ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ConsoleRow.Height = !show ? new GridLength(0) : full ? new GridLength(1, GridUnitType.Star) : new GridLength(Math.Clamp(ActualHeight * 0.28, 120, 400));
        if (!show) Active.FocusList();
    }
}
