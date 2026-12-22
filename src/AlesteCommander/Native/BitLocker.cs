using System.Diagnostics;
using System.IO;

namespace AlesteCommander.Native;

/// <summary>Drives that are locked by BitLocker. Windows itself asks for the password, as in Explorer; it is never seen here.</summary>
internal static class BitLocker
{
    /// <summary>FVE_E_LOCKED_VOLUME, plain or inside of a Win32 error code.</summary>
    public static bool IsLocked(Exception e) => (uint)e.HResult is 0x80310000 or 0x80370000;

    /// <summary>Opens the window of Windows for a drive such as "J:\" and waits until it is closed. True when the drive can be read then.</summary>
    public static async Task<bool> UnlockAsync(string root)
    {
        using Process? window = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "bdeunlock.exe"), root) { UseShellExecute = true });
        if (window is not null) await window.WaitForExitAsync();
        // The drive may need a moment after the password was accepted.
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (await Task.Run(() => new DriveInfo(root).IsReady)) return true;
            await Task.Delay(100);
        }
        return false;
    }
}
