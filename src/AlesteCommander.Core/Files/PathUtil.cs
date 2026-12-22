using System.IO;

namespace AlesteCommander.Core.Files;

public static class PathUtil
{
    public static string WithSlash(string path) => path.EndsWith('\\') ? path : path + "\\";

    /// <summary>
    /// Adds the \\?\ prefix to paths the classic API cannot handle: those that are too long, and those with a name it misreads,
    /// because it would then open, move or delete another item.
    /// </summary>
    public static string Extended(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || (path.Length < 248 && !IsMisread(path))) return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    /// <summary>
    /// True for a name in the path that Windows does not take as it is. It cuts off a dot or a space at the end, so "report." opens "report",
    /// and "nul" is a device that swallows everything. Git Bash makes such files.
    /// </summary>
    public static bool IsMisread(string path)
    {
        foreach (Range range in path.AsSpan().Split('\\'))
            if (path.AsSpan(range) is var name && (name is [.., '.' or ' '] and not ("." or "..") || name.Equals("nul", StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    /// <summary>
    /// Makes a full path of what the user typed in a directory: "docs" lies below it, "\docs" on its drive, and "." and ".." are resolved.
    /// Path.GetFullPath would use the drive this program was started from, and shorten names that end in a dot.
    /// </summary>
    public static string Full(string path, string directory)
    {
        path = path.Replace('/', '\\');
        // Another spelling of "\\?\", which leads to other computers just as well. With the usual one, it is known as such everywhere.
        if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = @"\\?" + path[3..];
        if (!Path.IsPathFullyQualified(path))
        {
            string drive = Path.GetPathRoot(directory)?.TrimEnd('\\') ?? "";
            if (path.StartsWith('\\')) path = drive + path;
            else if (path.Length < 2 || path[1] != ':') path = Combine(directory, path);
            // "d:" is the root of a drive, "d:docs" lies below the directory when that is on the same drive.
            else path = path.Length > 2 && path[..2].Equals(drive, StringComparison.OrdinalIgnoreCase) ? Combine(directory, path[2..]) : path[..2] + "\\" + path[2..];
        }
        string root = Path.GetPathRoot(path)!;
        var parts = new List<string>();
        foreach (string part in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            if (part != "..") { if (part != ".") parts.Add(part); }
            else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
        return parts.Count == 0 ? Normalize(root) : WithSlash(root) + string.Join('\\', parts);
    }

    /// <summary>A path from an input field or a script: maybe quoted, with variables, or relative to a directory.</summary>
    public static string FromInput(string text, string directory) => Full(Environment.ExpandEnvironmentVariables(text).Trim(' ', '"'), directory);

    /// <summary>Takes the dots and spaces off the ends of all names, as Windows would do. For names that are made new.</summary>
    public static string WithoutLooseEnds(string path) =>
        string.Join('\\', path.Replace('/', '\\').Split('\\').Select(name => name is "." or ".." ? name : name.TrimEnd('.', ' ')));

    /// <summary>
    /// The path from an input field for a file that is to be made. New names lose the dots and spaces at their ends, but a directory that has such a name
    /// already keeps it: without them, the file would come into another one. Looks at the disk when there are such names.
    /// </summary>
    public static string ForNewFile(string text, string directory)
    {
        string path = FromInput(text, directory);
        if (!IsMisread(path)) return path;
        string result = Path.GetPathRoot(path)!;
        string[] names = path[result.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < names.Length; i++)
        {
            string name = names[i].TrimEnd('.', ' ');
            if (name != names[i] && i < names.Length - 1 && NativeFind.Get(Combine(result, names[i])) is { IsDirectory: true }) name = names[i];
            if (name.Length > 0) result = Combine(result, name);
        }
        return result;
    }

    /// <summary>The start page, from which the network and the other places open.</summary>
    public const string NetworkRoot = @"\\";

    public static bool IsNetwork(string path) => path.Length >= 2 && path.AsSpan().TrimEnd('\\').IsEmpty;

    /// <summary>True for "c:\", "c:", "\\", "\\server" and "\\server\share".</summary>
    public static bool IsRoot(string path)
    {
        if (IsNetwork(path)) return true;
        string trimmed = path.TrimEnd('\\');
        if (trimmed.Length == 2 && trimmed[1] == ':') return true;
        return IsUnc(trimmed) && trimmed.AsSpan(2).Count('\\') <= 1;
    }

    public static bool IsUnc(string path) => path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>
    /// True for the network, also behind a drive letter. A computer that is switched off may take a minute to answer, so the window must not
    /// wait for such paths. This itself asks no other computer.
    /// </summary>
    public static bool IsRemote(string path) => IsUnc(path) || path.StartsWith(@"\??\", StringComparison.Ordinal) || (path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]) && new DriveInfo(path[..1]).DriveType == DriveType.Network);

    /// <summary>True for "\\server" without a share.</summary>
    public static bool IsServer(string path)
    {
        string trimmed = path.TrimEnd('\\');
        return IsUnc(trimmed) && trimmed.Length > 2 && !trimmed[2..].Contains('\\');
    }

    /// <summary>Parent of a directory path, or null at a drive root or the network.</summary>
    public static string? Parent(string path)
    {
        string trimmed = path.TrimEnd('\\');
        if (trimmed.Length <= 2) return null;
        if (IsServer(trimmed)) return Places.NameOf(trimmed) is not null || Places.IsLinux(trimmed) ? NetworkRoot : Places.Network;
        int slash = trimmed.LastIndexOf('\\');
        if (slash < 0) return null;
        string parent = trimmed[..slash];
        if (parent.Length == 2 && parent[1] == ':') return parent + "\\";
        return parent;
    }

    public static string FileName(string path)
    {
        string trimmed = path.TrimEnd('\\');
        return trimmed[(trimmed.LastIndexOf('\\') + 1)..];
    }

    /// <summary>Canonical form for comparing and displaying directories: roots keep their slash, others lose it.</summary>
    public static string Normalize(string path)
    {
        // Spaces at the end may belong to the name. Typed paths lose them where they are entered.
        path = path.TrimStart().Trim('"').Replace('/', '\\');
        if (IsNetwork(path)) return NetworkRoot;
        if (path.Length == 2 && path[1] == ':') return path + "\\";
        if (path.Length == 3 && path[1] == ':') return path;
        return path.Length > 2 ? path.TrimEnd('\\') : path;
    }

    public static bool Same(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the path is the directory itself or lies somewhere below it.</summary>
    public static bool IsInside(string path, string directory) =>
        Same(path, directory) ||
        path.StartsWith(WithSlash(Normalize(directory)), StringComparison.OrdinalIgnoreCase);

    public static string Combine(string directory, string name) => WithSlash(directory) + name;

    /// <summary>Volume identity used to decide between a rename and a copy.</summary>
    public static string Root(string path) => Path.GetPathRoot(path)?.TrimEnd('\\').ToUpperInvariant() ?? "";

    /// <summary>First free name of the form "name (2).ext" in the directory of the path.</summary>
    public static string UniqueName(string path) => UniqueName(path, p => NativeFind.Get(p) is not null);

    public static string UniqueName(string path, Func<string, bool> isTaken)
    {
        if (!isTaken(path)) return path;
        string directory = Path.GetDirectoryName(path) ?? "";
        string name = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(directory, $"{name} ({i}){extension}");
            if (!isTaken(candidate)) return candidate;
        }
    }

    public static bool IsValidName(string name) =>
        name.Length is > 0 and <= 255 &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        name is not ("." or "..") && !IsMisread(name);
}
