using System.IO;
using System.Runtime.InteropServices;

namespace AlesteCommander.Core.Files;

/// <summary>The drives of this PC, as the lists show them.</summary>
public static partial class Drives
{
    /// <summary>
    /// How the targets begin of the letters that the program itself has given to network directories. Windows takes it for "UNC", as "subst" writes it for the drives
    /// of the user. A letter is recognized by it that another window of the program uses, or that was left behind when the program was ended.
    /// </summary>
    public const string OwnTarget = @"\??\Unc\";

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int QueryDosDevice(string device, [Out] char[] targets, int length);

    /// <summary>Leaves out the letters that the program itself has given to network directories.</summary>
    public static DriveInfo[] All() => DriveInfo.GetDrives().Where(d => Target(d.Name[0])?.StartsWith(OwnTarget, StringComparison.Ordinal) != true).ToArray();

    /// <summary>Where a letter leads, as the kernel of Windows writes it. Null when it is free.</summary>
    public static string? Target(char letter)
    {
        char[] targets = new char[2048];
        // The first one counts, those behind it are covered by it.
        return QueryDosDevice($"{letter}:", targets, targets.Length) > 0 ? new string(targets, 0, Array.IndexOf(targets, '\0')) : null;
    }
}
