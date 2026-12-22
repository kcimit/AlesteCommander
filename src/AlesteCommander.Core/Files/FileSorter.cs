using System.Runtime.InteropServices;

namespace AlesteCommander.Core.Files;

public enum SortField { Name, Extension, Size, Date, Attributes }

public readonly record struct SortSpec(SortField Field, bool Descending)
{
    /// <summary>Same field: flip. New field: names ascend, sizes and dates start with the biggest and newest.</summary>
    public SortSpec Toggle(SortField field) => field == Field
        ? this with { Descending = !Descending }
        : new SortSpec(field, field is SortField.Size or SortField.Date);
}

public static partial class FileSorter
{
    [LibraryImport("shlwapi.dll", EntryPoint = "StrCmpLogicalW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogical(string a, string b);

    [LibraryImport("kernel32.dll", EntryPoint = "LCMapStringEx", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int LCMapString(string? locale, uint flags, string text, int length, byte* key, int size, nint version, nint reserved, nint handle);

    /// <summary>The order of Windows and Double Commander. That of .NET puts "_" before all other signs, so that "#recycle" would be the last of the directories that begin with it.</summary>
    private static unsafe byte[] KeyOf(string name)
    {
        const uint sortKey = 0x400, ignoreCase = 1;
        const int usual = 512;
        byte* buffer = stackalloc byte[usual];
        int size = LCMapString(null, sortKey | ignoreCase, name, -1, buffer, usual, 0, 0, 0);
        if (size > 0) return new Span<byte>(buffer, size).ToArray();
        var key = new byte[LCMapString(null, sortKey | ignoreCase, name, -1, null, 0, 0, 0, 0)];
        fixed (byte* place = key) LCMapString(null, sortKey | ignoreCase, name, -1, place, key.Length, 0, 0, 0);
        return key;
    }

    private readonly record struct Entry(FileItem Item, byte[]? Key);

    public static void Sort(List<FileItem> items, SortSpec spec, bool naturalNames = false, bool directoriesFirst = true)
    {
        if (items.Count < 2) return;

        var entries = new Entry[items.Count];
        // Sort keys turn every later name comparison into a memcmp, which matters in huge directories.
        if (naturalNames)
            for (int i = 0; i < entries.Length; i++) entries[i] = new Entry(items[i], null);
        else if (entries.Length > 4000)
            Parallel.For(0, entries.Length, i => entries[i] = new Entry(items[i], KeyOf(items[i].Name)));
        else
            for (int i = 0; i < entries.Length; i++) entries[i] = new Entry(items[i], KeyOf(items[i].Name));

        int sign = spec.Descending ? -1 : 1;
        Array.Sort(entries, (a, b) =>
        {
            if (a.Item.IsParent != b.Item.IsParent) return a.Item.IsParent ? -1 : 1;
            if (directoriesFirst && a.Item.IsDirectory != b.Item.IsDirectory) return a.Item.IsDirectory ? -1 : 1;

            int order = spec.Field switch
            {
                SortField.Extension => string.Compare(a.Item.Extension, b.Item.Extension, StringComparison.OrdinalIgnoreCase),
                SortField.Size => a.Item.EffectiveSize.CompareTo(b.Item.EffectiveSize),
                SortField.Date => a.Item.ModifiedUtcTicks.CompareTo(b.Item.ModifiedUtcTicks),
                SortField.Attributes => string.CompareOrdinal(a.Item.AttributeText, b.Item.AttributeText),
                _ => 0,
            };
            if (order != 0) return sign * order;

            int byName = naturalNames ? StrCmpLogical(a.Item.Name, b.Item.Name) : a.Key.AsSpan().SequenceCompareTo(b.Key);
            if (byName == 0) byName = string.CompareOrdinal(a.Item.Name, b.Item.Name);
            return spec.Field == SortField.Name ? sign * byName : byName;
        });
        for (int i = 0; i < entries.Length; i++) items[i] = entries[i].Item;
    }
}
