using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Core.Files;

/// <param name="Command">Starts the uninstaller that came with the program.</param>
public sealed record InstalledProgram(string Name, string Version, string Publisher, string Directory, string Command)
{
    public string Details => string.Join("\n", new[] { ("Version", Version), ("Publisher", Publisher), ("Directory", Directory), ("Uninstaller", Command) }
        .Where(d => d.Item2.Length > 0).Select(d => $"{d.Item1}: {d.Item2}"));
}

/// <summary>The same programs as in the settings of Windows, without the apps of its store.</summary>
public static partial class InstalledPrograms
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>For tests, which have programs of their own.</summary>
    internal static Func<CancellationToken, IEnumerable<FileItem>> Source { get; set; } = OfRegistry;

    internal static Listing List(CancellationToken ct) => Places.Page(Places.Uninstaller, LocationKind.Programs, Source(ct));

    private static IEnumerable<FileItem> OfRegistry(CancellationToken ct)
    {
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? all = root.OpenSubKey(Uninstall);
            if (all is null) continue;
            foreach (FileItem item in Of(all, $@"{Places.Uninstaller}\{hive} {view}", ct)) yield return item;
        }
    }

    internal static IEnumerable<FileItem> Of(RegistryKey all, string path, CancellationToken ct)
    {
        foreach (string name in all.GetSubKeyNames())
        {
            ct.ThrowIfCancellationRequested();
            if (Entry(name) is { } item) yield return item;
        }

        FileItem? Entry(string name)
        {
            try
            {
                using RegistryKey? one = all.OpenSubKey(name);
                return one is null ? null : Read(one, $@"{path}\{name}");
            }
            // Some programs protect their entry, and an uninstaller that is just running takes its own away. The others are still to be seen.
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException) { return null; }
        }
    }

    /// <summary>Null for parts and updates of other programs, which Windows does not show either.</summary>
    internal static FileItem? Read(RegistryKey key, string path)
    {
        string Text(string name) => (key.GetValue(name) as string ?? "").Trim();
        string title = Text("DisplayName"), command = Removing(Text("UninstallString"));
        if (title.Length == 0 || command.Length == 0 || key.GetValue("SystemComponent") is 1 || Text("ParentKeyName").Length > 0
            || Text("ReleaseType") is "Security Update" or "Update Rollup" or "Hotfix") return null;
        return new FileItem
        {
            Name = title, FullPath = path, Icon = Text("DisplayIcon"),
            Length = key.GetValue("EstimatedSize") is int kilobytes ? (uint)kilobytes * 1024L : 0,
            ModifiedUtcTicks = DateTime.TryParseExact(Text("InstallDate"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out DateTime installed) ? installed.Ticks : Changed(key),
            Program = new InstalledProgram(title, Text("DisplayVersion"), Text("Publisher"), Text("InstallLocation"), command),
        };
    }

    /// <summary>Many programs do not tell when they were installed. Windows then takes the time of their entry as well.</summary>
    private static long Changed(RegistryKey key) =>
        RegQueryInfoKey(key.Handle, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, out long time) == 0 ? NativeFind.Ticks(time) : 0;

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryInfoKeyW")]
    private static partial int RegQueryInfoKey(SafeRegistryHandle key, nint className, nint classLength, nint reserved, nint keys, nint longestKey, nint longestClass,
        nint values, nint longestValue, nint longestData, nint security, out long lastWrite);

    [GeneratedRegex(@"^(""?(?:[^""]*\\)?msiexec(?:\.exe)?""?\s+)[/-](?:i|package)\s*(?=""?\{[0-9a-f-]{36}\})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Installing();

    /// <summary>The packages of Windows Installer often name the command that opens their setup or repairs them. The same with /X removes them.</summary>
    internal static string Removing(string command) => Installing().Replace(command, "$1/X");

    [GeneratedRegex(@"\.(?:exe|com|bat|cmd)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EndOfProgram();

    /// <summary>Divides a command into program and parameters. Many have a path with spaces and no quotes.</summary>
    public static (string File, string Arguments) Split(string command, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        command = Environment.ExpandEnvironmentVariables(command).Trim();
        if (command.StartsWith('"'))
        {
            int quote = command.IndexOf('"', 1);
            return quote < 0 ? (command[1..], "") : (command[1..quote], command[(quote + 1)..].Trim());
        }
        // The longest file that exists: of "C:\Program Files\x.exe /remove", nobody means "C:\Program.exe".
        for (int end = command.Length; end > 0; end = command.LastIndexOf(' ', end - 1))
            if (Path.IsPathFullyQualified(command[..end]) && exists(command[..end].TrimEnd())) return (command[..end].TrimEnd(), command[end..].Trim());
        // The program is gone. The error has to name it, and what the first word of its path leads to must not run in its place.
        if (Path.IsPathFullyQualified(command))
        {
            int length = EndOfProgram().Match(command) is { Success: true } end ? end.Index + end.Length : command.Length;
            return (command[..length], command[length..].Trim());
        }
        int space = command.IndexOf(' ');
        return space < 0 ? (command, "") : (command[..space], command[space..].Trim());
    }
}
