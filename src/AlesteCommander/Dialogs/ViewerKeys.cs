using System.Windows.Input;

namespace AlesteCommander.Dialogs;

/// <summary>What the viewer shows at the moment.</summary>
[Flags]
public enum ViewerPart { Text = 1, Markdown = 2, Word = 4, Image = 8, Pdf = 16, Formatted = Markdown | Word, Searchable = Text | Formatted, All = Searchable | Image | Pdf }

/// <summary>A key of the viewer, for the lists that F1 opens there and in the main window.</summary>
/// <param name="Keys">All keys that do the same, for reading.</param>
/// <param name="For">Where it does something.</param>
/// <param name="Key">One of them, which is pressed when the line is chosen.</param>
internal sealed record ViewerKey(string Keys, string Action, ViewerPart For, Key Key, ModifierKeys Modifiers = 0)
{
    public static readonly IReadOnlyList<ViewerKey> All =
    [
        new("Right, PgDn, Space, N", "Next image", ViewerPart.Image, Key.Right),
        new("Left, PgUp, BkSp, P", "Previous image", ViewerPart.Image, Key.Left),
        new("Home", "First image", ViewerPart.Image, Key.Home),
        new("End", "Last image", ViewerPart.Image, Key.End),
        new("Del", "Delete the image", ViewerPart.Image, Key.Delete),
        new("Shift+Del", "Delete the image permanently", ViewerPart.Image, Key.Delete, ModifierKeys.Shift),
        new("Right", "Next page of a PDF file", ViewerPart.Pdf, Key.Right),
        new("Left", "Previous page of a PDF file", ViewerPart.Pdf, Key.Left),
        new("Ctrl+G", "Go to a page of a PDF file", ViewerPart.Pdf, Key.G, ModifierKeys.Control),
        new("N, Alt+Right", "Next file", ViewerPart.All & ~ViewerPart.Image, Key.N),
        new("P, Alt+Left", "Previous file", ViewerPart.All & ~ViewerPart.Image, Key.P),
        new("BkSp", "Back to the file with the link", ViewerPart.All, Key.Back),
        new("F7, Ctrl+F", "Find", ViewerPart.Searchable, Key.F7),
        new("F3", "Find next", ViewerPart.Searchable, Key.F3),
        new("Shift+F3", "Find previous", ViewerPart.Searchable, Key.F3, ModifierKeys.Shift),
        new("Ctrl+G", "Go to a row or percentage of a text", ViewerPart.Searchable, Key.G, ModifierKeys.Control),
        new("+", "Zoom in", ViewerPart.All & ~ViewerPart.Text, Key.Add),
        new("-", "Zoom out", ViewerPart.All & ~ViewerPart.Text, Key.Subtract),
        new("Num*", "Real size", ViewerPart.All & ~ViewerPart.Text, Key.Multiply),
        new("F", "Fit the image into the window", ViewerPart.Image, Key.F),
        new("F", "Whole page or whole width of a PDF file", ViewerPart.Pdf, Key.F),
        new("W", "Wrap lines", ViewerPart.Text, Key.W),
        new("1", "Show as text", ViewerPart.All, Key.D1),
        new("2", "Show as binary", ViewerPart.All, Key.D2),
        new("3", "Show as hex", ViewerPart.All, Key.D3),
        new("6", "Show as image or formatted again", ViewerPart.Text, Key.D6),
        new("A", "Read the text as ANSI", ViewerPart.Text | ViewerPart.Markdown, Key.A),
        new("S", "Read the text as OEM", ViewerPart.Text | ViewerPart.Markdown, Key.S),
        new("Z", "Read the text as UTF-8", ViewerPart.Text | ViewerPart.Markdown, Key.Z),
        new("X", "Read the text as UTF-16", ViewerPart.Text | ViewerPart.Markdown, Key.X),
        new("Ctrl+A", "Select all", ViewerPart.Searchable, Key.A, ModifierKeys.Control),
        new("Ctrl+C", "Copy the image or the selected text", ViewerPart.Searchable | ViewerPart.Image, Key.C, ModifierKeys.Control),
        new("F2", "Read the file again", ViewerPart.All, Key.F2),
        new("F11, Alt+Enter", "Full screen", ViewerPart.All, Key.F11),
        new("Esc, Q", "Close", ViewerPart.All, Key.Escape),
    ];
}
