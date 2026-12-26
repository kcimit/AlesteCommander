using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;

namespace AlesteCommander.Native;

/// <summary>
/// A copy that is carried to other computers brings .NET along, in the directory "dotnet" beside the program (Publish-Portable.ps1). The program finds it by itself,
/// but the helpers in "Programs" would look for an installed one.
/// </summary>
internal static class OwnDotNet
{
    /// <param name="run">For tests, which must not start a program with other rights.</param>
    public static Process? Start(ProcessStartInfo start, string? home = null, Func<ProcessStartInfo, Process?>? run = null)
    {
        const int needsAdministrator = 740;
        run ??= Process.Start;
        ProcessStartInfo own = Prepare(start, home);
        try { return run(own); }
        // Only the shell has Windows ask for these rights. It gives the program nothing of its own, so that one needs an installed .NET.
        catch (Win32Exception e) when (e.NativeErrorCode == needsAdministrator && own != start) { return run(start); }
    }

    /// <summary>
    /// Leads a helper that needs .NET to the one that came along. All others are left alone: whoever is told of a place looks nowhere else,
    /// and programs of this computer can need versions that are only installed. So can those with 32 bits, because only the .NET for 64 came along.
    /// </summary>
    public static ProcessStartInfo Prepare(ProcessStartInfo start, string? home = null)
    {
        home ??= AppContext.BaseDirectory;
        string dotnet = Path.Combine(home, "dotnet"), program = start.FileName;
        if (start.Verb.Length > 0 || !Path.IsPathFullyQualified(program) || !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return start;
        program = Path.GetFullPath(program);
        bool isHelper = program.StartsWith(Path.Combine(home, "Programs") + "\\", StringComparison.OrdinalIgnoreCase);
        if (!isHelper || !File.Exists(Path.ChangeExtension(program, ".runtimeconfig.json")) || !Directory.Exists(dotnet) || !Has64Bits(program)) return start;
        // Without the shell, because only then a program can be given something of its own.
        var own = new ProcessStartInfo(start.FileName, start.Arguments) { UseShellExecute = false, WorkingDirectory = start.WorkingDirectory };
        foreach (string name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64" }) own.Environment[name] = dotnet;
        return own;
    }

    private static bool Has64Bits(string program)
    {
        try
        {
            using var file = new PEReader(File.OpenRead(program));
            return file.PEHeaders.CoffHeader.Machine == Machine.Amd64;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException) { return false; }
    }
}
