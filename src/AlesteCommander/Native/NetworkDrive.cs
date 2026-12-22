using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using AlesteCommander.Core.Files;
using Microsoft.Win32;

namespace AlesteCommander.Native;

/// <summary>
/// Gives network directories a drive letter, so that commands can run there. cmd.exe cannot work in "\\server\share":
/// it goes on in the Windows directory, where a command such as "del *.log" would hit the wrong files.
/// A letter stays until the program ends, because what a command has started, such as Word with a document, goes on using it,
/// and often nothing tells that it does: the document may have gone to a Word that was open already.
/// </summary>
public static partial class NetworkDrive
{
    private const int RawTarget = 1, Remove = 2, ExactMatch = 4, NoBroadcast = 8;

    [LibraryImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DefineDosDevice(int flags, string device, string target);

    /// <summary>The letters by the shares they lead to.</summary>
    private static readonly Dictionary<string, char> Letters = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Letters of drives that are not there at the moment, such as an encrypted volume that is not mounted yet. Tests give their own.</summary>
    internal static Func<IReadOnlyCollection<char>> Remembered { get; set; } = FromRegistry;

    /// <summary>The same directory by a drive letter.</summary>
    /// <exception cref="IOException">All letters are taken.</exception>
    public static string LocalPath(string directory)
    {
        string root = Path.GetPathRoot(directory)!, target = Drives.OwnTarget + root.Trim('\\');
        lock (Letters)
        {
            // Another program may have given the letter to something else in the meantime, and no command may run there.
            if (Letters.TryGetValue(target, out char letter) && !LeadsTo(letter, target)) { Release(target, letter); letter = default; }
            if (letter == default) letter = Take(root, target);
            return $@"{letter}:\{directory[root.Length..].TrimStart('\\')}";
        }
    }

    private static char Take(string root, string target)
    {
        var all = Enumerable.Range(0, 23).Select(i => (char)('Z' - i)).ToList();
        // Windows keeps every definition of a letter, so that one of another window, or left behind by one, can be used as well: each takes back only its own.
        char letter = all.Find(c => LeadsTo(c, target));
        if (letter == default)
        {
            var used = Environment.GetLogicalDrives().Select(d => char.ToUpperInvariant(d[0])).ToHashSet();
            letter = all.Where(c => !used.Contains(c)).OrderBy(Remembered().Contains).FirstOrDefault();
        }
        if (letter == default || !DefineDosDevice(RawTarget | NoBroadcast, $"{letter}:", target)) throw new IOException($"There is no free drive letter for {root}, and commands cannot run there without one.");
        return Letters[target] = letter;
    }

    private static HashSet<char> FromRegistry()
    {
        const string volume = @"\DosDevices\";
        try
        {
            using RegistryKey? network = Registry.CurrentUser.OpenSubKey("Network"), volumes = Registry.LocalMachine.OpenSubKey(@"SYSTEM\MountedDevices");
            var names = (network?.GetSubKeyNames() ?? []).Concat((volumes?.GetValueNames() ?? []).Where(n => n.StartsWith(volume, StringComparison.OrdinalIgnoreCase)).Select(n => n[volume.Length..]));
            return names.Where(n => n.Length > 0).Select(n => char.ToUpperInvariant(n[0])).ToHashSet();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException) { return []; } // then every free letter is as good as the others
    }

    /// <summary>Not by a drive that the user has given to the same share with "subst", which is written in another way.</summary>
    private static bool LeadsTo(char letter, string target) =>
        Drives.Target(letter) is { } now && now.StartsWith(Drives.OwnTarget, StringComparison.Ordinal) && now.Equals(target, StringComparison.OrdinalIgnoreCase);

    private static void Release(string target, char letter)
    {
        DefineDosDevice(RawTarget | Remove | ExactMatch | NoBroadcast, $"{letter}:", target);
        Letters.Remove(target);
    }

    /// <summary>For the end of the program.</summary>
    public static void ReleaseAll()
    {
        lock (Letters)
            foreach (var (target, letter) in Letters.ToList()) Release(target, letter);
    }
}
