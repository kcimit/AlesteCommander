using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Core.Operations;

/// <summary>Removes unfinished copies that could not be deleted when a copy was interrupted, because the server did not answer any more or still held them open.</summary>
internal static class Leftovers
{
    /// <summary>Returns false when it has to be tried again later.</summary>
    /// <param name="source">What was copied. Null for a temporary file, whose name nobody else uses. Otherwise the user may have put a good file there meanwhile, which stays.</param>
    public static bool TryRemove(string path, string? source)
    {
        try
        {
            if (NativeFind.Find(path) is null) return true;
            if (source is not null && !CopyCheck.IsPart(source, path)) return true;
        }
        // Without the source nobody can tell, and what is there may be all that is left of it.
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException && !Connection.IsLost(e)) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return TransferOperation.Discard(path);
    }

    /// <summary>Goes on as long as the program runs.</summary>
    public static void RemoveLater(IEnumerable<(string Path, string? Source)> files, Func<int, TimeSpan>? pause = null)
    {
        var left = files.ToList();
        if (left.Count == 0) return;
        new Thread(() =>
        {
            for (int i = 0; left.Count > 0; i++)
            {
                Thread.Sleep(pause?.Invoke(i) ?? TimeSpan.FromSeconds(Math.Min(300, 15 << Math.Min(i, 5))));
                left.RemoveAll(f => TryRemove(f.Path, f.Source));
            }
        }) { IsBackground = true, Name = "removing unfinished copies" }.Start();
    }
}
