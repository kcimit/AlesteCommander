using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Core.Rename;

/// <summary>What a page offers: a video together with its images, or one of the two.</summary>
public enum SetKind { VideoAndImages, VideoOrImages }

/// <summary>A downloaded set gets a directory whose name is made of the text on its page.</summary>
public sealed partial record DownloadedSet(SetKind Kind, string Name)
{
    [GeneratedRegex(@"\b\d{1,2}/\d{1,2}/\d{4}\b")]
    private static partial Regex AmericanDate();

    /// <summary>
    /// Counters and empty lines do not matter. When the third line ends in "Photos" or "of video", the page is for one of the two and the name becomes
    /// "Model date Title"; otherwise the first two lines, title and [site], move to the end. Null when there are too few lines.
    /// </summary>
    public static DownloadedSet? Parse(string text)
    {
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => !l.All(c => char.IsDigit(c) || " .+,".Contains(c))).ToList();
        if (lines.Count < 3) return null;
        SetKind kind = lines[2].EndsWith("of video", StringComparison.Ordinal) || lines[2].EndsWith(" Photos", StringComparison.Ordinal) ? SetKind.VideoOrImages : SetKind.VideoAndImages;
        if (kind == SetKind.VideoOrImages && lines.Count < 4) return null;
        string name = kind == SetKind.VideoOrImages
            ? $"{lines[1]} {AmericanDate().Replace(lines[3], IsoDate)} {lines[0]}"
            : string.Join(' ', [.. lines.Skip(3), lines[2], $"[{lines[1].Replace(" ", "")}]", lines[0]]);
        name = string.Concat(name.Replace('\t', ' ').Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.', ' ');
        return name.Length == 0 ? null : new DownloadedSet(kind, name);
    }

    private static string IsoDate(Match date) =>
        DateOnly.TryParseExact(date.Value, "M/d/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day) ? $"{day:yyyy-MM-dd}" : date.Value;

    /// <summary>What the page offers for download.</summary>
    public static string Expected(SetKind kind) => kind == SetKind.VideoAndImages ? "one MP4 and one ZIP file" : "one MP4 or ZIP file";

    /// <summary>Where the files go in that directory, or null when they are not what the page offers.</summary>
    public static IReadOnlyList<TransferItem>? Place(SetKind kind, IReadOnlyList<string> files, string directory)
    {
        static bool Is(string file, string extension) => Path.GetExtension(file).Equals(extension, StringComparison.OrdinalIgnoreCase);
        TransferItem To(string file, string name) => new(file, PathUtil.Combine(directory, name));
        if (kind == SetKind.VideoOrImages) return files is [var single] && (Is(single, ".mp4") || Is(single, ".zip")) ? [To(single, PathUtil.FileName(single))] : null;
        return files.Count == 2 && files.FirstOrDefault(f => Is(f, ".mp4")) is { } video && files.FirstOrDefault(f => Is(f, ".zip")) is { } images
            ? [To(video, "4k.mp4"), To(images, "images.zip")] : null;
    }
}
