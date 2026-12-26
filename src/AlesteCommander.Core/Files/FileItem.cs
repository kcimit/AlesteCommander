using System.IO;

namespace AlesteCommander.Core.Files;

/// <summary>One row of a file panel. Immutable apart from selection, calculated size and comment.</summary>
public sealed class FileItem
{
    public const uint TagSymlink = 0xA000000C;
    public const uint TagMountPoint = 0xA0000003;

    private string? _baseName;
    private string? _extension;

    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public long Length { get; init; }
    public long ModifiedUtcTicks { get; init; }
    public FileAttributes Attributes { get; init; }
    public uint ReparseTag { get; init; }
    public bool IsParent { get; init; }

    /// <summary>What has this icon, when it is not the item itself: a file, a drive such as "c:\", or a name of the shell.</summary>
    public string? Icon { get; init; }

    /// <summary>A drive that is not available, such as a card reader without a card. It is shown faded.</summary>
    public bool IsAway { get; init; }

    /// <summary>Set for the entries of the uninstaller, which are no files.</summary>
    public InstalledProgram? Program { get; init; }

    /// <summary>Path inside the archive, when the item comes from one.</summary>
    public string? InnerPath { get; init; }

    /// <summary>What CalculatedSize holds as long as there is no size.</summary>
    public const long SizeUnknown = -1, SizeWaiting = -2, SizeInWork = -3;

    /// <summary>Size of a directory once it was calculated, otherwise one of the negative values above.</summary>
    public long CalculatedSize { get; set; } = SizeUnknown;

    public bool IsSelected { get; set; }

    /// <summary>Environment.TickCount64 of the moment the row should start to glow; 0 means never.</summary>
    public long FlashStart { get; set; }

    /// <summary>Free slot for the UI to cache the resolved highlight color.</summary>
    public object? HighlightCache { get; set; }

    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
    public bool IsHidden => (Attributes & FileAttributes.Hidden) != 0;
    public bool IsSystem => (Attributes & FileAttributes.System) != 0;
    public bool IsReadOnly => (Attributes & FileAttributes.ReadOnly) != 0;

    /// <summary>True for real links only. OneDrive placeholders are reparse points too but are not links.</summary>
    public bool IsLink => (Attributes & FileAttributes.ReparsePoint) != 0 && ReparseTag is TagSymlink or TagMountPoint;

    public DateTime Modified => ModifiedUtcTicks <= 0
        ? DateTime.MinValue
        : new DateTime(ModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime();

    /// <summary>Size used for sorting and totals: the calculated size for directories, the length for files.</summary>
    public long EffectiveSize => IsDirectory ? Math.Max(0, CalculatedSize) : Length;

    public string BaseName { get { SplitName(); return _baseName!; } }
    public string Extension { get { SplitName(); return _extension!; } }

    /// <summary>Only the hidden and write protected flags, at fixed positions.</summary>
    public string AttributeText => (IsReadOnly, IsHidden) switch
    {
        (true, true) => "rh",
        (true, false) => "r",
        (false, true) => "h",
        _ => "",
    };

    private void SplitName()
    {
        if (_baseName is not null) return;
        if (IsDirectory || IsParent || Program is not null)
        {
            _extension = "";
            _baseName = Name;
            return;
        }
        // A leading dot is part of the name (".gitignore" has no extension), as in Double Commander.
        int slash = Name.LastIndexOf('\\');
        int dot = Name.LastIndexOf('.');
        if (dot > slash + 1)
        {
            _extension = Name[(dot + 1)..];
            _baseName = Name[..dot];
        }
        else
        {
            _extension = "";
            _baseName = Name;
        }
    }

    public static FileItem Parent(string parentPath, long modifiedUtcTicks, FileAttributes attributes) => new()
    {
        Name = "..",
        FullPath = parentPath,
        IsParent = true,
        ModifiedUtcTicks = modifiedUtcTicks,
        Attributes = attributes | FileAttributes.Directory,
    };

    public override string ToString() => FullPath;
}
