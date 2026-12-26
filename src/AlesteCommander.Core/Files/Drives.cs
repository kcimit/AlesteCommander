using System.IO;
using System.Runtime.InteropServices;

namespace AlesteCommander.Core.Files;

/// <summary>Away is a card reader without a card, or a share whose computer does not answer.</summary>
public enum DriveState { Ready, Locked, Away }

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

    /// <summary>FVE_E_LOCKED_VOLUME of BitLocker, plain or inside of a Win32 error code.</summary>
    public static bool IsLocked(Exception e) => (uint)e.HResult is 0x80310000 or 0x80370000;

    /// <summary>
    /// Whether a drive can be opened, and its name. Can take a minute, when it is on another computer. Only asks through .NET, which keeps Windows from asking for a disk
    /// in a window of its own.
    /// </summary>
    public static (DriveState State, string Label) Look(DriveInfo drive)
    {
        try { return (DriveState.Ready, drive.VolumeLabel); }
        catch (IOException e) when (IsLocked(e)) { return (DriveState.Locked, ""); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (drive.IsReady ? DriveState.Ready : DriveState.Away, ""); }
    }

    /// <summary>What to say about a drive instead of its name.</summary>
    public static string Describe(DriveState state, string label) => state switch { DriveState.Locked => "locked by BitLocker", DriveState.Away => "not available", _ => label };

    /// <summary>Where a letter leads, as the kernel of Windows writes it. Null when it is free.</summary>
    public static string? Target(char letter)
    {
        char[] targets = new char[2048];
        // The first one counts, those behind it are covered by it.
        return QueryDosDevice($"{letter}:", targets, targets.Length) > 0 ? new string(targets, 0, Array.IndexOf(targets, '\0')) : null;
    }
}
