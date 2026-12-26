using AlesteCommander.Commands;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Settings;
using AlesteCommander.Dialogs;

namespace AlesteCommander.ViewModels;

/// <summary>What the view models need from the program. The main window implements it, tests use a simple stand-in.</summary>
public interface IAppHost
{
    AppSettings Settings { get; }
    SessionState Session { get; }
    SettingsStore Store { get; }
    CommandRegistry Commands { get; }
    OperationManager Operations { get; }
    (string Title, string Path) ActiveDirectory { get; }

    void SaveSettings();
    void ReplaceSettings(AppSettings settings);
    void RegisterScripts();
    /// <param name="renamed">What has a new name. Search results are found again by their paths, so they have to know.</param>
    void RefreshPanels(IReadOnlyList<(string From, string To)>? renamed = null);
    void OpenExternally(string path);
    Task EditFileAsync(string path);
    Task GoToAsync(string directory, string name);
    Task ShowResultsAsync(IReadOnlyList<FileItem> items, string origin);
    /// <summary>Copies a file of a phone or camera to a temporary directory. Null when that did not work, which was told already.</summary>
    Task<string?> FetchAsync(FileItem file);
}

/// <summary>Questions and messages. Every window has its own, so that they appear in front of it.</summary>
public interface IDialogs
{
    IOperationPrompts Prompts { get; }
    void Message(string title, string text);
    bool Confirm(string title, string text, string action);
    /// <summary>Returns the index of the button, or -1 when the question was closed.</summary>
    int Choose(string title, string text, params string[] buttons);
    string? Ask(string title, string prompt, string text = "", bool multiline = false);
    object? Pick(string title, IReadOnlyList<PickerItem> items);
    void View(IReadOnlyList<string> files, int index);
}
