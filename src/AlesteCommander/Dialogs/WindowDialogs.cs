using System.Windows;
using AlesteCommander.Core.Operations;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Dialogs;

/// <summary>The real dialogs, in front of a window.</summary>
internal sealed class WindowDialogs(Window owner) : IDialogs
{
    public IOperationPrompts Prompts { get; } = new UiPrompts(owner);
    public void Message(string title, string text) => MessageDialog.Show(owner, title, text, ["OK"]);
    public bool Confirm(string title, string text, string action) => MessageDialog.Confirm(owner, title, text, action);
    public int Choose(string title, string text, params string[] buttons) => MessageDialog.Show(owner, title, text, buttons);
    public string? Ask(string title, string prompt, string text = "", bool multiline = false) => InputDialog.Show(owner, title, prompt, text, multiline: multiline);
    public object? Pick(string title, IReadOnlyList<PickerItem> items) => PickerDialog.Pick(owner, title, items, 720)?.Value;
    public void View(IReadOnlyList<string> files, int index) => new ViewerWindow(owner, files, index).Show();
}
