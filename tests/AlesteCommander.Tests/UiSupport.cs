using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AlesteCommander.Commands;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Settings;
using AlesteCommander.Dialogs;

namespace AlesteCommander.Tests;

/// <summary>
/// One UI thread with the resources of the program, shared by all UI tests. Its windows open on a desktop of their own, which nobody sees: they do not take
/// the keyboard from whoever works at the PC, and neither that nor another test run takes it from them.
/// </summary>
public sealed class UiThread : IDisposable
{
    private readonly Dispatcher _dispatcher;

    [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(nint desktop);

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint model);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();

    /// <summary>Windows removes the desktop when the process ends.</summary>
    private static void Hide()
    {
        const uint all = 0x10000000, apartment = 2;
        nint desktop = CreateDesktop($"aleste-test-{Environment.ProcessId}", 0, 0, 0, all, 0);
        if (desktop == 0) throw new Win32Exception();
        // Only a thread without windows can change over, and COM has made one already, for the apartment of the thread.
        CoUninitialize();
        bool changed = SetThreadDesktop(desktop);
        int error = Marshal.GetLastWin32Error();
        Marshal.ThrowExceptionForHR(CoInitializeEx(0, apartment));
        if (!changed) throw new Win32Exception(error);
    }

    public UiThread()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            try
            {
                Hide();
#pragma warning disable WPF0001
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, ThemeMode = ThemeMode.Dark };
#pragma warning restore WPF0001
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/AlesteCommander;component/Theme.xaml") });
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception e) { ready.TrySetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        _dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    public Task Run(Func<Task> test) => _dispatcher.InvokeAsync(test).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(60));

    public void Dispose() => _dispatcher.InvokeShutdown();
}

[CollectionDefinition("ui")]
public sealed class UiCollection : ICollectionFixture<UiThread>;

/// <summary>The real main window, outside of the visible desktop and with its own settings.</summary>
public sealed class TestWindow : IAsyncDisposable
{
    public TempDirectory Temp { get; } = new();
    public MainWindow Main { get; private set; } = null!;

    public static async Task<TestWindow> OpenAsync(Action<TempDirectory>? prepare = null, Action<AppSettings>? change = null)
    {
        var test = new TestWindow();
        Directory.CreateDirectory(test.Temp["left"]);
        Directory.CreateDirectory(test.Temp["right"]);
        prepare?.Invoke(test.Temp);
        var store = new SettingsStore(test.Temp["config"]);
        AppSettings settings = AppSettings.CreateDefault();
        change?.Invoke(settings);
        store.Save(settings);
        store.Save(new SessionState { Maximized = false, Width = 1536, Height = 900 });
        await test.ShowAsync(store, [test.Temp["left"], test.Temp["right"]]);
        return test;
    }

    public async Task ShowAsync(SettingsStore store, IReadOnlyList<string> paths)
    {
        Show(store, paths);
        await Ui.Until(() => Main.Left_.Tab.Listing is not null && Main.Right_.Tab.Listing is not null && Main.Left_.List.ActualHeight > 0, "both panels to load");
    }

    /// <summary>Does not wait for the panels.</summary>
    public void Show(SettingsStore store, IReadOnlyList<string> paths)
    {
        Main = new MainWindow(store, paths) { WindowState = WindowState.Normal, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        Main.Show();
    }

    public string[] LeftNames => Main.Left_.Tab.View.Where(i => !i.IsParent).Select(i => i.Name).ToArray();
    public string[] RightNames => Main.Right_.Tab.View.Where(i => !i.IsParent).Select(i => i.Name).ToArray();

    /// <summary>Runs the command of a key. Returns when it has finished or is waiting for something, such as a dialog.</summary>
    public Task Press(string keys)
    {
        KeyChord chord = KeyChord.Parse(keys)!.Value;
        Assert.True(Main.Commands.Lookup(chord) is not null, $"{keys} is not bound");
        return Ui.Post(() => Main.ProcessChord(chord));
    }

    public void Key(Key key, ModifierKeys modifiers = 0) => Assert.True(Main.HandleListKey(key, modifiers), $"{key} is not handled");

    public async ValueTask DisposeAsync()
    {
        foreach (Window window in Application.Current.Windows.Cast<Window>().Where(w => w != Main).ToList())
        {
            // A test that failed can leave changes in an editor. Without an answer to its question, all tests after this one would fail as well.
            if (window is EditorWindow) _ = window.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (Application.Current.Windows.OfType<MessageDialog>().FirstOrDefault() is { } question) _ = Ui.Click(question, "Don't save"); });
            window.Close();
        }
        // The main window would ask about operations that a failed test has left behind, and nobody answers.
        foreach (FileOperation operation in Main.Operations.Active) operation.Cancel();
        for (int i = 0; i < 100 && Main.Operations.Active.Count > 0; i++) await Task.Delay(30);
        Main.Close();
        await Task.Delay(30);
        Temp.Dispose();
    }
}

public static class Ui
{
    /// <summary>For files that the program may just be writing. The usual ways to read would keep it from that, and it would ask whether to try again.</summary>
    public static byte[] Bytes(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        file.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>The same as text.</summary>
    public static string Text(string path) => new StreamReader(new MemoryStream(Bytes(path))).ReadToEnd();

    public static async Task Until(Func<bool> condition, string what, int milliseconds = 10000)
    {
        long end = Environment.TickCount64 + milliseconds;
        while (!Holds())
        {
            if (Environment.TickCount64 > end) Assert.Fail("Waited in vain for " + what + Open());
            await Task.Delay(15);
        }

        bool Holds()
        {
            try { return condition(); }
            catch (IOException) { return false; } // the file is just being written
        }

        static string Open()
        {
            var texts = Application.Current.Windows.Cast<Window>().Where(w => w is not MainWindow)
                .Select(w => $"\n[{w.Title}] " + string.Join(" | ", All<TextBlock>(w).Select(t => t.Text).Where(t => t.Length > 0).Take(12)));
            return string.Concat(texts);
        }
    }

    public static async Task<T> Window<T>() where T : Window
    {
        T? found = null;
        await Until(() => (found = Application.Current.Windows.OfType<T>().FirstOrDefault(w => w.IsLoaded)) is not null, "window " + typeof(T).Name);
        return found!;
    }

    public static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (T inner in All<T>(child)) yield return inner;
        }
    }

    /// <summary>
    /// Posts an action instead of calling it: a modal dialog blocks its caller, but not whatever is in the queue.
    /// </summary>
    public static async Task Post(Action action)
    {
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(action);
        await Dispatcher.Yield(DispatcherPriority.Background);
    }

    public static Task Click(Window window, string text)
    {
        Button button = All<Button>(window).Where(b => b.Content is string s && s.StartsWith(text, StringComparison.Ordinal)).MinBy(b => ((string)b.Content).Length) // "Skip" before "Skip all"
            ?? throw new InvalidOperationException($"No button \"{text}\" in \"{window.Title}\": {string.Join(", ", All<Button>(window).Select(b => b.Content))}");
        Assert.True(button.IsEnabled, $"\"{text}\" is disabled");
        // Like a real click: raises the event and runs the command.
        return Post(() => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke());
    }

    public static void Key(UIElement target, Key key, bool repeated = false)
    {
        var source = PresentationSource.FromVisual(target)!;
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        if (repeated) typeof(KeyEventArgs).GetMethod("SetRepeat", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(args, [true]);
        target.RaiseEvent(args);
    }

    /// <summary>Renders a window to a PNG when the ALESTE_SHOTS variable names a directory. Always lays it out, so broken templates fail.</summary>
    public static async Task Shot(FrameworkElement element, string name)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        element.UpdateLayout();
        if (Environment.GetEnvironmentVariable("ALESTE_SHOTS") is not { Length: > 0 } directory) return;
        await Task.Delay(400); // icons arrive in the background
        const double scale = 1.25;
        var bitmap = new RenderTargetBitmap((int)(element.ActualWidth * scale), (int)(element.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(directory);
        using FileStream stream = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(stream);
    }
}
