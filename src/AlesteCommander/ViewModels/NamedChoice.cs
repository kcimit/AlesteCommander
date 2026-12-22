namespace AlesteCommander.ViewModels;

/// <summary>
/// Named entries of the settings as a choice, with "(none)" in front. Several windows can show and change the same list, so what is chosen
/// in one of them is found by its name: its place may belong to another entry by now.
/// </summary>
internal static class NamedChoice
{
    public static List<string> Names<T>(IEnumerable<T> entries, Func<T, string> name) => entries.Select(name).Prepend("(none)").ToList();

    /// <summary>Index of the chosen entry in the settings, -1 when there is none or when it was deleted elsewhere.</summary>
    public static int Find<T>(List<T> entries, Func<T, string> name, IReadOnlyList<string> shown, int chosen)
    {
        if (chosen <= 0 || chosen >= shown.Count) return -1;
        // Names that come from Double Commander can repeat, so the place counts first, as long as the name there is right.
        return chosen <= entries.Count && name(entries[chosen - 1]) == shown[chosen] ? chosen - 1 : entries.FindIndex(e => name(e) == shown[chosen]);
    }
}
