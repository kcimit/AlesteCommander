using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Settings;

/// <summary>Finds the first highlight rule for a row.</summary>
public sealed class Highlighter
{
    private sealed record Rule(MaskSet? Masks, long AgeTicks, int Index);
    private readonly List<Rule> _rules = [];

    public Highlighter(IReadOnlyList<HighlightRule> rules)
    {
        for (int i = 0; i < rules.Count; i++)
        {
            HighlightRule rule = rules[i];
            bool hasMasks = !string.IsNullOrWhiteSpace(rule.Masks);
            if (!hasMasks && rule.NotOlderThan is null) continue;
            _rules.Add(new Rule(hasMasks ? MaskSet.Parse(rule.Masks) : null,
                rule.NotOlderThan is { } age ? SearchQuery.Age(age, rule.Unit).Ticks : 0, i));
        }
    }

    /// <summary>Index of the matching rule, or -1. File type rules do not color directories, age rules do.</summary>
    public int Match(FileItem item, long nowUtcTicks)
    {
        string name = PathUtil.FileName(item.Name); // the flat view names its files by path
        foreach (Rule rule in _rules)
        {
            if (rule.Masks is not null && (item.IsDirectory || !rule.Masks.Matches(name))) continue;
            if (rule.AgeTicks > 0 && item.ModifiedUtcTicks < nowUtcTicks - rule.AgeTicks) continue;
            return rule.Index;
        }
        return -1;
    }
}
