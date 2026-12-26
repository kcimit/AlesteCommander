using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Panels;

/// <summary>State of one directory tab.</summary>
public sealed class PanelTab
{
    public string Path { get; set; } = "";
    public SortSpec Sort { get; set; }
    public string Filter { get; set; } = "";
    public bool IsFlat { get; set; }

    /// <summary>Directories the flat view was limited to, or null.</summary>
    public IReadOnlyList<string>? FlatRoots { get; set; }

    /// <summary>Everything that was listed, sorted. Null until the tab is shown for the first time.</summary>
    public Listing? Listing { get; set; }

    /// <summary>What remains after the filter and the hidden files switch.</summary>
    public List<FileItem> View { get; set; } = [];

    public string CurrentName { get; set; } = "";

    /// <summary>The same item by its path, or empty when only its name is known.</summary>
    public string CurrentPath { get; set; } = "";

    /// <summary>A new name that gets the cursor with the next refresh that ends, or null.</summary>
    public string? NextName { get; set; }

    public double Offset { get; set; }

    private CancellationTokenSource _measuring = new();

    /// <summary>Ends when the tab shows something else or is closed: nobody waits for the sizes of its directories then.</summary>
    public CancellationToken Measuring => _measuring.Token;

    public void StopMeasuring()
    {
        _measuring.Cancel();
        _measuring = new();
    }

    public List<string> Back { get; } = [];
    public List<string> Forward { get; } = [];

    public string Title
    {
        get
        {
            if (Listing?.IsFound == true) return "Search results";
            if (PathUtil.IsNetwork(Path)) return Path;
            return Places.NameOf(Path) ?? (PathUtil.IsRoot(Path) && !DeviceFiles.IsPath(Path) ? Path.TrimEnd('\\') : PathUtil.FileName(Path));
        }
    }

    /// <summary>The path as it is shown: "Recycle Bin" and the like instead of what stands for them.</summary>
    public string Shown => Places.NameOf(Path) ?? (DeviceFiles.IsPath(Path) ? Places.NameOf(Places.ThisPc) + Path[Places.ThisPc.Length..] : Path);
}
