using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;

namespace AlesteCommander.Core.Files;

/// <summary>
/// The computers of the network. Those that Windows is or was connected to, or that were opened here, are known at once;
/// the search of Windows for others takes seconds and often finds nothing.
/// </summary>
public static partial class NetworkPlaces
{
    private const int Connected = 1, Remembered = 3, AnyType = 0, Disk = 1, Interactive = 8, Temporary = 4;

    private static readonly ConcurrentDictionary<string, string> Computers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock Gate = new();
    private static Task<bool> _search = Task.FromResult(false);

    internal static Listing List()
    {
        Remember(Connections(Connected).Concat(Connections(Remembered)));
        return Places.Page(Places.Network, LocationKind.Server, Computers.Values.Select(name => new FileItem { Name = name, FullPath = PathUtil.NetworkRoot + name, Attributes = FileAttributes.Directory }));
    }

    /// <summary>Notes the computers of all paths such as \\computer\share. Returns whether one was new.</summary>
    public static bool Remember(IEnumerable<string> paths)
    {
        bool any = false;
        foreach (string path in paths)
            if (PathUtil.IsUnc(path) && path.Split('\\')[2] is { Length: > 0 } name and not ("?" or ".") && name[0] != '<' && !Places.IsLinux(PathUtil.NetworkRoot + name))
                any |= Computers.TryAdd(name, name);
        return any;
    }

    /// <summary>Lets Windows look for computers, as in the folder "Network" of the Explorer. Returns whether there are new ones.</summary>
    public static Task<bool> SearchAsync()
    {
        lock (Gate)
        {
            return _search.IsCompleted ? _search = Search() : _search;
        }

        // Televisions and printers have other paths and are left out.
        static async Task<bool> Search()
        {
            const int networkFolder = 18;
            return Remember((await ShellFolder.ItemsAsync(networkFolder).ConfigureAwait(false)).Select(i => i.Path));
        }
    }

    /// <summary>"\\server\share" for the letter of a network drive such as "V:". This asks no other computer.</summary>
    internal static string? TargetOf(string drive)
    {
        char[] path = new char[1024];
        int length = path.Length;
        return WNetGetConnection(drive, path, ref length) == 0 ? new string(path, 0, Array.IndexOf(path, '\0')) : null;
    }

    /// <summary>Lists a path. When a computer or share asks for a name and password, so does Windows, in front of the given window.</summary>
    public static Listing List(string path, nint window, CancellationToken ct)
    {
        try { return ListingService.List(path, ct); }
        catch (Exception e) when (NeedsLogon(path, e) && !ct.IsCancellationRequested)
        {
            if (!LogOn(path, window)) throw;
        }
        return ListingService.List(path, ct);
    }

    /// <summary>"Access denied" deeper inside a share is about the rights of one directory, not about the logon.</summary>
    internal static bool NeedsLogon(string path, Exception e) =>
        PathUtil.IsUnc(path) && !path.StartsWith(@"\\?\", StringComparison.Ordinal) && (e.HResult & 0xFFFF) switch
        {
            86 or 1326 or 1330 or 1907 => true, // wrong or expired password, unknown user
            5 => PathUtil.IsRoot(path),
            _ => false,
        };

    private static bool LogOn(string path, nint window)
    {
        string[] parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        nint name = Marshal.StringToHGlobalUni($@"\\{parts[0]}\{(parts.Length > 1 ? parts[1] : "IPC$")}");
        try
        {
            var resource = new NetResource { Type = parts.Length > 1 ? Disk : AnyType, RemoteName = name };
            return WNetAddConnection3(window, in resource, null, null, Interactive | Temporary) == 0;
        }
        finally { Marshal.FreeHGlobal(name); }
    }

    private static unsafe List<string> Connections(int scope)
    {
        var paths = new List<string>();
        if (WNetOpenEnum(scope, AnyType, 0, 0, out nint handle) != 0) return paths;
        const int size = 32768;
        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            while (true)
            {
                int count = -1, bytes = size;
                if (WNetEnumResource(handle, ref count, buffer, ref bytes) != 0) return paths;
                var resources = (NetResource*)buffer;
                for (int i = 0; i < count; i++)
                    if (Marshal.PtrToStringUni(resources[i].RemoteName) is { } path) paths.Add(path);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            _ = WNetCloseEnum(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NetResource
    {
        public int Scope, Type, DisplayType, Usage;
        public nint LocalName, RemoteName, Comment, Provider;
    }

    [LibraryImport("mpr.dll", EntryPoint = "WNetGetConnectionW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WNetGetConnection(string drive, [Out] char[] path, ref int length);

    [LibraryImport("mpr.dll", EntryPoint = "WNetOpenEnumW")]
    private static partial int WNetOpenEnum(int scope, int type, int usage, nint resource, out nint handle);

    [LibraryImport("mpr.dll", EntryPoint = "WNetEnumResourceW")]
    private static partial int WNetEnumResource(nint handle, ref int count, nint buffer, ref int size);

    [LibraryImport("mpr.dll")]
    private static partial int WNetCloseEnum(nint handle);

    [LibraryImport("mpr.dll", EntryPoint = "WNetAddConnection3W", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WNetAddConnection3(nint window, in NetResource resource, string? password, string? user, int flags);
}
