using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Settings;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;

namespace AlesteCommander;

public partial class App : Application
{
    /// <summary>Such as "0.2.0", from Directory.Build.props.</summary>
    public static string Version { get; } = typeof(App).Assembly.GetName().Version!.ToString(3);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // The helper of another process of the program: no window, no settings.
        if (e.Args is [Administrator.Argument, var pipe])
        {
            Administrator.Serve(pipe);
            Shutdown();
            return;
        }
        DispatcherUnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();
        DarkMode.EnableForMenus();

        // AlesteCommander.exe [--config directory] [left path] [right path]
        string? config = null;
        var paths = new List<string>();
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--config" && i + 1 < e.Args.Length) config = e.Args[++i];
            else paths.Add(e.Args[i].Trim('"'));
        }
        var store = new SettingsStore(SettingsStore.DefaultDirectory(config));
        var window = new MainWindow(store, paths);
        MainWindow = window;
        // Kill and not Environment.Exit, which waits for code of others that can hang as well.
        EndWith(window, store.DirectoryPath, TimeSpan.FromSeconds(5), Process.GetCurrentProcess().Kill);
        window.Show();
    }

    /// <summary>
    /// Ends the program when it is still there some time after its window was closed. WPF ends it when a message arrives, and that message can get lost: then the
    /// program stays without a window and locks its files. Nothing is lost by this, because the window has saved everything and cancelled the operations before it closes.
    /// </summary>
    /// <param name="end">Runs on a thread of its own, because the one of the window may never wake up.</param>
    internal static void EndWith(Window window, string directory, TimeSpan patience, Action end) => window.Closed += (_, _) => new Thread(() =>
    {
        Thread.Sleep(patience);
        // The directory can be on a computer that does not answer.
        Task.Run(() => Log(directory, $"The program was still running {patience.TotalSeconds:0.#} seconds after its window was closed, and was ended.")).Wait(1000);
        end();
    }) { IsBackground = true, Name = "End" }.Start(); // in the background, because it must not keep the program from ending by itself

    private static bool _isReporting;

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Report(e.Exception, MainWindow);
    }

    /// <summary>Writes an error down and shows it. An exception in here would end the program, and whatever it is copying.</summary>
    internal static void Report(Exception error, Window? main, Action<string>? showPlainly = null)
    {
        Log((main as MainWindow)?.Store.DirectoryPath ?? Path.GetTempPath(), error.ToString());
        // An error in the layout comes back until its cause is gone. One message at a time is enough.
        if (_isReporting) return;
        _isReporting = true;
        try { MessageDialog.Show(main is { IsLoaded: true } ? main : null, "Unexpected error", error.Message, ["OK"]); }
        catch (Exception)
        {
            // Then no window of the program can be laid out any more, but Windows can still show a message.
            showPlainly ??= text => MessageBox.Show(text, "Aleste Commander", MessageBoxButton.OK, MessageBoxImage.Error);
            showPlainly(error.Message);
        }
        finally { _isReporting = false; }
    }

    private static void Log(string directory, string text)
    {
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "errors.log"), $"{DateTime.Now:s} {Version} {text}\n\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
