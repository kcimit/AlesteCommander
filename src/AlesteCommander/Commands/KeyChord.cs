using System.Runtime.InteropServices;
using System.Windows.Input;

namespace AlesteCommander.Commands;

/// <summary>A key with modifiers in the notation of Double Commander: "Ctrl+Shift+F7", "Num+", "Alt+Del".</summary>
public readonly partial record struct KeyChord(string Key, ModifierKeys Modifiers)
{
    private static readonly Dictionary<Key, string> Names = new()
    {
        [System.Windows.Input.Key.Return] = "Enter", [System.Windows.Input.Key.Escape] = "Esc", [System.Windows.Input.Key.Back] = "BkSp",
        [System.Windows.Input.Key.Delete] = "Del", [System.Windows.Input.Key.Insert] = "Ins", [System.Windows.Input.Key.Prior] = "PgUp", [System.Windows.Input.Key.Next] = "PgDn",
        [System.Windows.Input.Key.Home] = "Home", [System.Windows.Input.Key.End] = "End", [System.Windows.Input.Key.Left] = "Left", [System.Windows.Input.Key.Right] = "Right",
        [System.Windows.Input.Key.Up] = "Up", [System.Windows.Input.Key.Down] = "Down", [System.Windows.Input.Key.Tab] = "Tab", [System.Windows.Input.Key.Space] = "Space",
        [System.Windows.Input.Key.Add] = "Num+", [System.Windows.Input.Key.Subtract] = "Num-", [System.Windows.Input.Key.Multiply] = "Num*", [System.Windows.Input.Key.Divide] = "Num/",
        [System.Windows.Input.Key.Apps] = "Menu", [System.Windows.Input.Key.Pause] = "Pause",
    };

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static partial uint MapVirtualKey(uint code, uint type);

    public static KeyChord? From(Key key, ModifierKeys modifiers)
    {
        string? name = Name(key);
        return name is null ? null : new KeyChord(name, modifiers);
    }

    private static string? Name(Key key)
    {
        if (Names.TryGetValue(key, out string? name)) return name;
        if (key is >= System.Windows.Input.Key.A and <= System.Windows.Input.Key.Z) return key.ToString();
        if (key is >= System.Windows.Input.Key.D0 and <= System.Windows.Input.Key.D9) return ((char)('0' + (key - System.Windows.Input.Key.D0))).ToString();
        if (key is >= System.Windows.Input.Key.F1 and <= System.Windows.Input.Key.F24) return key.ToString();
        if (key is >= System.Windows.Input.Key.NumPad0 and <= System.Windows.Input.Key.NumPad9) return "Num" + (key - System.Windows.Input.Key.NumPad0);
        if (key is >= System.Windows.Input.Key.Oem1 and <= System.Windows.Input.Key.Oem102)
        {
            // The character printed on the key depends on the keyboard layout.
            char c = (char)(MapVirtualKey((uint)KeyInterop.VirtualKeyFromKey(key), 2) & 0x7FFF);
            // The extra key of European keyboards stands where "\" is on others.
            if (key == System.Windows.Input.Key.Oem102) return "\\";
            return c > ' ' ? char.ToUpperInvariant(c).ToString() : null;
        }
        return null;
    }

    public static KeyChord? Parse(string text)
    {
        ModifierKeys modifiers = 0;
        string rest = text.Trim();
        while (true)
        {
            if (Take("Ctrl+")) modifiers |= ModifierKeys.Control;
            else if (Take("Shift+")) modifiers |= ModifierKeys.Shift;
            else if (Take("Alt+")) modifiers |= ModifierKeys.Alt;
            else if (Take("Win+")) modifiers |= ModifierKeys.Windows;
            else break;
        }
        return rest.Length == 0 ? null : new KeyChord(rest.Length == 1 ? rest.ToUpperInvariant() : rest, modifiers);

        bool Take(string prefix)
        {
            if (!rest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || rest.Length == prefix.Length) return false;
            rest = rest[prefix.Length..];
            return true;
        }
    }

    public bool Equals(KeyChord other) => Modifiers == other.Modifiers && string.Equals(Key, other.Key, StringComparison.OrdinalIgnoreCase);
    public override int GetHashCode() => HashCode.Combine(Modifiers, StringComparer.OrdinalIgnoreCase.GetHashCode(Key ?? ""));

    public override string ToString() =>
        (Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") +
        (Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + (Modifiers.HasFlag(ModifierKeys.Windows) ? "Win+" : "") + Key;

    /// <summary>Keys a text field needs for itself.</summary>
    public bool BelongsToTextField => (Key.ToUpperInvariant(), Modifiers) switch
    {
        ("A" or "C" or "V" or "X" or "Z" or "Y", ModifierKeys.Control) => true,
        ("DEL" or "INS" or "HOME" or "END" or "LEFT" or "RIGHT" or "BKSP", 0 or ModifierKeys.Shift or ModifierKeys.Control or ModifierKeys.Control | ModifierKeys.Shift) => true,
        ("UP" or "DOWN" or "TAB" or "ENTER" or "SPACE", 0 or ModifierKeys.Shift) => true,
        var (key, modifiers) when key.StartsWith("NUM", StringComparison.Ordinal) => modifiers is 0 or ModifierKeys.Shift,
        var (key, modifiers) when key.Length == 1 => modifiers is 0 or ModifierKeys.Shift,
        _ => false,
    };
}
