using System.IO;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Search;

public enum AgeUnit { Minutes, Hours, Days, Weeks, Months, Years }

/// <summary>Criteria of a file search. Saved ones serve as templates for marking and row highlighting.</summary>
public sealed record SearchQuery
{
    public string Name { get; init; } = "";
    public string StartPath { get; init; } = "";
    public string Masks { get; init; } = "*";
    public string ExcludeFiles { get; init; } = "";
    public string ExcludeDirectories { get; init; } = "";
    public bool PartialNames { get; init; } = true;
    public bool NameIsRegex { get; init; }
    public int Depth { get; init; } = -1;
    public bool FollowLinks { get; init; }
    public bool FindDirectories { get; init; } = true;

    public string Text { get; init; } = "";
    public bool CaseSensitive { get; init; }
    public bool TextIsRegex { get; init; }
    public bool NotContaining { get; init; }

    public int? NotOlderThan { get; init; }
    public AgeUnit NotOlderThanUnit { get; init; } = AgeUnit.Days;
    public DateTime? DateFrom { get; init; }
    public DateTime? DateTo { get; init; }
    public long? SizeFrom { get; init; }
    public long? SizeTo { get; init; }

    public bool? Hidden { get; init; }
    public bool? ReadOnly { get; init; }

    public static TimeSpan Age(int count, AgeUnit unit) => unit switch
    {
        AgeUnit.Minutes => TimeSpan.FromMinutes(count),
        AgeUnit.Hours => TimeSpan.FromHours(count),
        AgeUnit.Days => TimeSpan.FromDays(count),
        AgeUnit.Weeks => TimeSpan.FromDays(7.0 * count),
        AgeUnit.Months => TimeSpan.FromDays(30.4375 * count),
        _ => TimeSpan.FromDays(365.25 * count),
    };
}

/// <summary>Compiled form of a query: everything that can be decided from the directory entry alone.</summary>
public sealed class ItemFilter
{
    private readonly SearchQuery _query;
    private readonly MaskSet _include, _exclude;
    private readonly bool _hasExclude;
    private readonly Regex? _regex;

    public ItemFilter(SearchQuery query)
    {
        _query = query;
        _include = query.NameIsRegex ? MaskSet.All : MaskSet.Parse(query.Masks, query.PartialNames);
        _hasExclude = !string.IsNullOrWhiteSpace(query.ExcludeFiles);
        _exclude = MaskSet.Parse(query.ExcludeFiles);
        if (query.NameIsRegex) _regex = Pattern(query.Masks);
    }

    /// <summary>Some patterns need ages for an unlucky name. Without backtracking none does, but that does not know every construct.</summary>
    private static Regex Pattern(string text)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        TimeSpan limit = TimeSpan.FromSeconds(1);
        try { return new Regex(text, options | RegexOptions.NonBacktracking, limit); }
        catch (NotSupportedException) { return new Regex(text, options, limit); }
    }

    private bool NameMatches(string name)
    {
        if (_regex is null) return _include.Matches(name);
        try { return _regex.IsMatch(name); }
        catch (RegexMatchTimeoutException e) { throw new RegexMatchTimeoutException($"The pattern for the names takes too long for \"{name}\". A simpler one is needed.", e); }
    }

    /// <summary>True when a content search or a size limit makes directories irrelevant.</summary>
    public bool FilesOnly => !_query.FindDirectories || _query.Text.Length > 0 || _query.SizeFrom is not null || _query.SizeTo is not null;

    /// <exception cref="RegexMatchTimeoutException">The pattern for the names is too slow.</exception>
    public bool Matches(FileItem item, long nowUtcTicks)
    {
        if (item.IsDirectory && FilesOnly) return false;
        string name = PathUtil.FileName(item.Name); // the flat view names its files by path
        if (!NameMatches(name)) return false;
        if (_hasExclude && _exclude.Matches(name)) return false;
        if (_query.NotOlderThan is { } age && item.ModifiedUtcTicks < nowUtcTicks - SearchQuery.Age(age, _query.NotOlderThanUnit).Ticks) return false;
        if (_query.DateFrom is { } from && item.Modified < from) return false;
        if (_query.DateTo is { } to && item.Modified >= to.Date.AddDays(1)) return false;
        if (_query.SizeFrom is { } min && item.Length < min) return false;
        if (_query.SizeTo is { } max && item.Length > max) return false;
        if (_query.Hidden is { } hidden && item.IsHidden != hidden) return false;
        if (_query.ReadOnly is { } readOnly && item.IsReadOnly != readOnly) return false;
        return true;
    }
}
