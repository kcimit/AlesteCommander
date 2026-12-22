using AlesteCommander.Core.Settings;

namespace AlesteCommander.Commands;

/// <param name="Glyph">Code point in the Windows icon font, 0 for none.</param>
public sealed record Command(string Name, string Title, string Category, int Glyph, string Tint, Func<string, Task> Run);

/// <summary>Every action of the program under the name it has in Double Commander. Keys, toolbar, palette and scripts all go through here.</summary>
public sealed class CommandRegistry
{
    private readonly Dictionary<string, Command> _commands = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<KeyChord, HotkeyBinding> _keys = [];
    private ILookup<string, string> _keysByCommand = Array.Empty<HotkeyBinding>().ToLookup(h => h.Command, h => h.Keys);

    public IEnumerable<Command> All => _commands.Values;

    public void Add(string name, string title, string category, Func<string, Task> run, int glyph = 0, string tint = "#D0D0D0") =>
        _commands[name] = new Command(name, title, category, glyph, tint, run);

    public void Add(string name, string title, string category, Action<string> run, int glyph = 0, string tint = "#D0D0D0") =>
        Add(name, title, category, p => { run(p); return Task.CompletedTask; }, glyph, tint);

    public void RemoveCategory(string category)
    {
        foreach (string name in _commands.Values.Where(c => c.Category == category).Select(c => c.Name).ToList()) _commands.Remove(name);
    }

    public Command? Find(string name) => _commands.GetValueOrDefault(name);

    public void SetKeys(IEnumerable<HotkeyBinding> bindings)
    {
        _keys = [];
        var list = bindings.ToList();
        foreach (HotkeyBinding binding in list)
            if (KeyChord.Parse(binding.Keys) is { } chord) _keys.TryAdd(chord, binding);
        _keysByCommand = list.Where(b => b.Parameter.Length == 0).ToLookup(b => b.Command, b => b.Keys, StringComparer.OrdinalIgnoreCase);
    }

    public HotkeyBinding? Lookup(KeyChord chord) => _keys.GetValueOrDefault(chord);

    public string KeysFor(string command) => string.Join(", ", _keysByCommand[command]);
}
