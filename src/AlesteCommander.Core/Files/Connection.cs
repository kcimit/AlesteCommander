using System.IO;

namespace AlesteCommander.Core.Files;

/// <summary>Tells errors of the network from those of files.</summary>
internal static class Connection
{
    /// <summary>True when a server did not answer or the connection to it broke. That may be over in a moment, and says nothing about the file.</summary>
    public static bool IsLost(int error) => error is 51 or 53 or 54 or 55 or 58 or 59 or 64 or 67 or 71 or 121 or 240 or 1203 or 1222 or 1225 or 1229 or (>= 1231 and <= 1237) or 2250;

    public static bool IsLost(Exception e) => e is IOException && IsOfWindows(e) && IsLost(e.HResult & 0xFFFF);

    /// <summary>False for errors that this program has found itself.</summary>
    public static bool IsOfWindows(Exception e) => e.HResult >>> 16 == 0x8007;
}
