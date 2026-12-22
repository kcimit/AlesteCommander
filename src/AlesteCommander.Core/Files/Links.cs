using System.IO;

namespace AlesteCommander.Core.Files;

/// <summary>What there is at the end of a path. Closed: nobody can tell. Elsewhere: it leads to another computer, and was not followed any further.</summary>
public enum PathEnd { There, Gone, Closed, Elsewhere }

/// <param name="Place">The path with its links replaced, as far as they were followed.</param>
/// <param name="Link">The first link on the way.</param>
/// <param name="Item">What is there, unless its directory cannot be listed.</param>
/// <param name="Reason">Why it is closed.</param>
/// <param name="Error">What Windows said then. It may be over at the next try.</param>
public readonly record struct PathTrace(PathEnd End, string Place, string? Link = null, FileItem? Item = null, string Reason = "", Exception? Error = null)
{
    /// <summary>For the user: why nothing can be read there.</summary>
    /// <param name="reason">When it is another one than that of the path itself.</param>
    public string Why(string? reason = null)
    {
        reason ??= Reason.Length > 0 ? Reason : "it is not there";
        return Link is null ? reason : $"the link \"{Link}\" leads to \"{Place}\": {reason}";
    }
}

/// <summary>
/// Follows the links in paths one by one. Whoever opens such a path connects to the computer that a link names, and Windows signs in there by itself.
/// Links can be made up like lists of checksums, for example on a USB drive.
/// </summary>
public sealed class Links
{
    /// <summary>Links can lead in a circle. Windows follows some more, so what is behind that many must not be opened either.</summary>
    internal const int Most = 40;

    internal const string TooMany = "too many links lead to each other";

    /// <summary>Two names of drives that need no letter. The second one is used for shadow copies.</summary>
    private const string Volume = @"\\?\Volume{", Device = @"\\?\GLOBALROOT\Device\HarddiskVolume";

    private readonly Func<string, FileItem?> _get;
    private readonly Func<string, string?> _target, _silent;

    /// <summary>The drives and shares that may be asked although they are on other computers: all on the way to the directory that the user has opened.</summary>
    private readonly HashSet<string> _own = [];

    /// <summary>Directories that are there, and the targets of those that are links. Windows can have "dir" and "DIR" side by side, and one of them can be a link.</summary>
    private readonly Dictionary<string, string?> _directories = new(StringComparer.Ordinal);

    private Links(Func<string, FileItem?> get, Func<string, string?> target, Func<string, string?> silent) => (_get, _target, _silent) = (get, target, silent);

    /// <summary>For the paths in a list. Its own directory may lie behind a link to another computer: the list comes from there.</summary>
    /// <param name="directory">One that the user has opened, or a file that they have chosen.</param>
    /// <param name="get">Gives the item at a path, as <see cref="NativeFind.Get"/> does.</param>
    /// <param name="target">Gives the target of a link, as <see cref="NativeFind.LinkTarget"/> does.</param>
    /// <param name="silent">Why a drive or share does not answer: asking it takes long. Null when it does. Gets its root, or a directory on it that the user has opened.</param>
    public static Links From(string directory, Func<string, FileItem?> get, Func<string, string?> target, Func<string, string?> silent)
    {
        var links = new Links(get, target, silent);
        for (int i = 0; i < Most; i++)
        {
            PathTrace trace = links.Follow(directory, isOpened: true);
            links._own.Add(Root(trace.Place));
            if (trace.End == PathEnd.There) links._directories[trace.Place] = null;
            if (trace.End != PathEnd.Elsewhere || Root(trace.Place).Length >= trace.Place.TrimEnd('\\').Length) break;
            directory = trace.Place;
        }
        return links;
    }

    /// <summary>Where a link leads that a program has found and the user has not chosen. Only when it is <see cref="PathEnd.There"/>, it may be opened.</summary>
    /// <param name="directory">What may be asked, when that is not the directory of the link.</param>
    public static PathTrace Of(string link, string? directory = null) => From(directory ?? Path.GetDirectoryName(link) ?? link, NativeFind.Get, NativeFind.LinkTarget, _ => null).Follow(link);

    /// <summary>
    /// For files that a program has found and opens by itself, such as all in a directory: why one must not be opened, because it is a link to another computer or nobody can
    /// tell where it leads. Otherwise null.
    /// </summary>
    public static string? WhyClosed(FileItem file) =>
        file.IsLink && Of(file.FullPath) is { End: not PathEnd.There } trace ? trace.Why(trace.End == PathEnd.Elsewhere ? "on another computer" : null) : null;

    public PathTrace Follow(string path) => Follow(path, isOpened: false);

    /// <param name="isOpened">The user has opened it. So the way there is no secret, and nobody needs rights for each directory on it.</param>
    private PathTrace Follow(string path, bool isOpened)
    {
        string? first = null;
        for (int links = 0; ; links++)
        {
            if (IsElsewhere(path)) return new(PathEnd.Elsewhere, path, first);
            string root = RootOf(path);
            // The root of a server may be closed although its directories are open.
            if (_silent(isOpened && PathUtil.IsRemote(path) && !IsVolume(path) ? path : root) is { } reason) return new(PathEnd.Closed, path, first, null, reason);
            if (links == Most) return new(PathEnd.Closed, path, first, null, TooMany);

            for (int end = Math.Min(root.Length, path.Length); ;)
            {
                if (end < path.Length && (end = path.IndexOf('\\', end + 1)) < 0) end = path.Length;
                string part = path[..end];
                bool isLast = end == path.Length;
                if (isLast || !_directories.TryGetValue(part, out string? next))
                {
                    PathTrace found = Look(part, isLast ? null : path.IndexOf('\\', end + 1) is > 0 and var below ? path[..below] : path, out next);
                    // Some servers even say that the directories above it do not exist.
                    if (isOpened && (found.End == PathEnd.Closed || !isLast)) found = found with { End = PathEnd.There, Reason = "" };
                    if (isLast && next is null || found.End != PathEnd.There) return found with { Place = path, Link = first };
                    if (!isLast) _directories[part] = next;
                }
                if (next is null) continue;
                first ??= part;
                path = isLast ? next : PathUtil.Combine(next, path[(end + 1)..]);
                break;
            }
        }
    }

    /// <param name="below">The same path with the next name. Null for the last one.</param>
    /// <param name="next">Where it leads, when it is a link.</param>
    private PathTrace Look(string path, string? below, out string? next)
    {
        next = null;
        FileItem? item = _get(path);
        bool isLink = item is { IsLink: true };
        if (item is null)
        {
            // Without the right to list a directory, one can still open the files in it. This does not follow a link either.
            try { isLink = (File.GetAttributes(PathUtil.Extended(path.Length <= RootOf(path).Length ? PathUtil.WithSlash(path) : path)) & FileAttributes.ReparsePoint) != 0; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new(PathEnd.Gone, path); }
            // Nobody needs rights for the directories above a file. But a link can be closed like that, too, and Windows would follow it.
            catch (UnauthorizedAccessException) when (below is not null && NativeFind.HasNoLinkOnTheWay(below)) { return new(PathEnd.There, path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return new(PathEnd.Closed, path, Reason: e.Message, Error: e); }
        }
        if (!isLink) return new(PathEnd.There, path, null, item);
        // A link can forbid to be read and still lead to another computer. The second try is for a share that was gone for a moment.
        if ((_target(path) ?? _target(path)) is not { } to) return new(PathEnd.Closed, path, Reason: $"nobody can tell where the link \"{path}\" leads");
        // On another computer, "D:\" is a drive over there. It follows its junctions itself, and Windows decides about other links to drives.
        bool isTheirs = PathUtil.IsRemote(path) && !IsVolume(path) && (item is { ReparseTag: FileItem.TagMountPoint } || (Path.IsPathFullyQualified(to) && (!PathUtil.IsRemote(to) || IsVolume(to))));
        if (to.Length > 0 && !isTheirs) next = PathUtil.Full(to, Path.GetDirectoryName(path) ?? path);
        return new(PathEnd.There, path, null, item);
    }

    /// <summary>The root of the drive or share, in a form that can be asked. All of the path when it begins with a name that only Windows itself uses: such a one can mean any computer.</summary>
    public static string RootOf(string path)
    {
        string root = Path.GetPathRoot(path) ?? "";
        if (path.StartsWith(Device, StringComparison.OrdinalIgnoreCase)) root = path.IndexOf('\\', Device.Length) is > 0 and var end ? path[..end] : path;
        if (IsVolume(path)) return PathUtil.WithSlash(root);
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) && !(path.Length > 5 && path[5] == ':') ? path : root;
    }

    private static string Root(string path) => RootOf(path).TrimEnd('\\').ToUpperInvariant();

    private static bool IsVolume(string path) => path.StartsWith(Volume, StringComparison.OrdinalIgnoreCase) || path.StartsWith(Device, StringComparison.OrdinalIgnoreCase);

    private bool IsElsewhere(string path) => PathUtil.IsRemote(path) && !IsVolume(path) && !_own.Contains(Root(path));
}
