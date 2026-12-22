using AlesteCommander.Commands;
using AlesteCommander.Dialogs;

namespace AlesteCommander.ViewModels;

/// <summary>One line of a settings page. Whatever is entered goes to the draft at once, if it is valid.</summary>
/// <param name="label">Text in front of the control. Fields that follow each other are aligned.</param>
public abstract class SettingField(string label = "") : ObservableObject
{
    public string Label => label;
    /// <summary>Extra space around fields without a label.</summary>
    public double Above { get; init; }
    public double Below { get; init; }
}

public sealed class HeadingField(string text) : SettingField
{
    public string Text => text;
}

public enum NoteStyle { Hint, Text, Plain, Result, Warning }

public sealed class NoteField(string text, NoteStyle style = NoteStyle.Hint) : SettingField
{
    public NoteStyle Style => style;
    public string Text { get; set => Set(ref field, value); } = text;
}

public sealed class FlagField(string text, bool start, Action<bool> store) : SettingField
{
    public string Text => text;
    public bool Value { get; set { if (Set(ref field, value)) store(value); } } = start;
}

/// <param name="width">0 uses all there is.</param>
public sealed class TextField(string label, string start, Action<string> store, double width = 0) : SettingField(label)
{
    public double Width => width;
    public string Text { get; set { if (Set(ref field, value)) store(value); } } = start;

    /// <summary>Text that is no number or out of range changes nothing.</summary>
    public static TextField Number(string label, double start, double min, double max, Action<double> store) => new(label, start.ToString("0.#"), text =>
    {
        if (double.TryParse(text, out double number) && number >= min && number <= max) store(number);
    }, 90);
}

public sealed class ChoiceField(string label, IReadOnlyList<string> choices, int start, Action<int> store) : SettingField(label)
{
    public IReadOnlyList<string> Choices => choices;
    /// <summary>-1 when the current value is none of the choices, such as a font that is not installed.</summary>
    public int Index { get; set { if (Set(ref field, value) && value >= 0) store(value); } } = start;
}

/// <summary>A color such as #2982DB. While it is being typed and not valid yet, the last valid one stays.</summary>
public sealed class ColorField(string label, string start, Action<string> store) : SettingField(label)
{
    public static readonly string[] Palette =
    [
        "#FFFFFF", "#E0E0E0", "#C0C0C0", "#808080", "#5D5D5D", "#3E3E3E", "#353535", "#141414", "#000000",
        "#FF0000", "#FF7B72", "#FF8000", "#FF9A72", "#FFD7D7", "#FFFF00", "#FFD166", "#B0B000", "#7A5C00",
        "#00FF00", "#7BD88F", "#00BD00", "#006400", "#00FFFF", "#6CB8F6", "#2982DB", "#0000FF", "#000080",
        "#FF00FF", "#FF8CFF", "#FF8AFF", "#C792EA", "#B7B7FF", "#800080", "#A0522D", "#8FBC8F", "#708090",
    ];

    public string Text
    {
        get;
        set
        {
            if (!Set(ref field, value)) return;
            IsValid = ColorText.Parse(value) is { A: > 0 };
            if (!IsValid) return;
            Color = value;
            store(value);
        }
    } = start;

    public string Color { get; private set => Set(ref field, value); } = start;
    public bool IsValid { get; private set => Set(ref field, value); } = true;
}

/// <summary>Several fields in one line.</summary>
public sealed class RowField(string label, params SettingField[] fields) : SettingField(label)
{
    public IReadOnlyList<SettingField> Fields => fields;
}

/// <summary>A keyboard shortcut. The window sets it to the combination that was pressed.</summary>
public sealed class KeysField(string label, string start, Action<string> store) : SettingField(label)
{
    public string Text { get; set { if (Set(ref field, value)) store(value); } } = start;
}

/// <summary>A command, chosen from the list of all commands.</summary>
public sealed class CommandField : SettingField
{
    private readonly CommandRegistry _commands;

    public CommandField(string label, string start, CommandRegistry commands, IDialogs dialogs, Action<string> store) : base(label)
    {
        _commands = commands;
        Text = Describe(start);
        ChooseCommand = new RelayCommand(() =>
        {
            var items = commands.All.OrderBy(c => c.Title).Select(c => new PickerItem(c.Title, c.Category, c.Name, c.Name)).ToList();
            if (dialogs.Pick("Command", items) is not string name) return;
            store(name);
            Text = Describe(name);
        });
    }

    public string Text { get; private set => Set(ref field, value); }
    public RelayCommand ChooseCommand { get; }

    private string Describe(string name) => _commands.Find(name) is { } c ? $"{c.Title}   ({name})" : name.Length > 0 ? name + "  (unknown)" : "Choose …";
}

public sealed class ActionField(params (string Text, Action Run)[] actions) : SettingField
{
    public IReadOnlyList<(string Text, RelayCommand Command)> Actions { get; } = actions.Select(a => (a.Text, new RelayCommand(a.Run))).ToList();
}

/// <summary>Fields that depend on another one and are made again when that changes.</summary>
public sealed class DependentFields(Func<IReadOnlyList<SettingField>> create) : SettingField
{
    public IReadOnlyList<SettingField> Fields { get; private set => Set(ref field, value); } = create();
    public void Update() => Fields = create();
}
