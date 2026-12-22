using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Core.Rename;

/// <summary>Names of downloaded picture sets and of the numbered images in them.</summary>
public static partial class PictureSets
{
    [GeneratedRegex(@"^\d\d ")]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"\[.*?\]")]
    private static partial Regex Tag();

    [GeneratedRegex(@"^\P{L}*(?<month>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)(?!\p{L})\D*(?<day>\d{1,2})\D+(?<year>\d{4})")]
    private static partial Regex Date();

    [GeneratedRegex(@"\d{4}-\d\d-\d\d \[.*\]$")]
    private static partial Regex Finished();

    /// <summary>"07 Title [Site] Mar 5, 2021" becomes "Title 2021-03-05 [Site]". Null when the name is built differently.</summary>
    public static string? DirectoryName(string name)
    {
        string rest = LeadingNumber().Replace(name, "");
        if (Tag().Match(rest) is not { Success: true } first) return null;
        Match date = Date().Match(Tag().Replace(rest[(first.Index + first.Length)..], " "));
        if (!date.Success) return null;
        string text = $"{date.Groups["year"].Value} {date.Groups["month"].Value} {date.Groups["day"].Value}";
        if (!DateOnly.TryParseExact(text, "yyyy MMM d", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day)) return null;
        string title = rest[..first.Index].Trim(), tags = string.Concat(Tag().Matches(rest).Select(m => m.Value));
        return $"{title} {day:yyyy-MM-dd} {tags}".Trim();
    }

    /// <summary>The name is already as DirectoryName would make it.</summary>
    public static bool IsFinished(string name) => Finished().IsMatch(name);

    public static bool IsImage(FileItem item) => !item.IsDirectory && item.Extension.ToLowerInvariant() is "jpg" or "jpeg";

    /// <summary>
    /// Gives the numbers at the end of image names the same length: "set-9.jpg" and "set-10.jpg" become "set-09.jpg" and "set-10.jpg".
    /// Returns nothing when there is nothing to do, or when the texts before the numbers differ in length, as these are no numbered images of one set.
    /// </summary>
    /// <param name="inBrackets">Also numbers that brackets, _ or - follow: "set (9).jpg" becomes "set (09).jpg".</param>
    public static List<RenameRow> PadNumbers(IReadOnlyList<FileItem> images, bool inBrackets = false)
    {
        var parts = images.Select(i =>
        {
            string name = RenameEngine.Plain(i).BaseName;
            int end = inBrackets ? name.AsSpan().TrimEnd("()_-[]").Length : name.Length;
            if (end == 0 || !char.IsAsciiDigit(name[end - 1])) end = name.Length;
            int digits = end;
            while (digits > 0 && char.IsAsciiDigit(name[digits - 1])) digits--;
            return (Text: name[..digits], Number: name[digits..end], End: name[end..]);
        }).ToList();
        if (parts.Select(p => p.Number.Length).Distinct().Count() < 2 || parts.Select(p => p.Text.Length).Distinct().Count() > 1) return [];
        int width = parts.Max(p => p.Number.Length);
        return RenameEngine.Validate(images, parts.Select(p => $"{p.Text}{p.Number.PadLeft(width, '0')}{p.End}.jpg").ToList());
    }
}

/// <summary>
/// Tidies all directories below the given ones: moves the images out of a lone directory "images", gives their numbers the same length
/// and puts the date in front of the site in the name of the directory. Goes on after errors; they are listed in Problems.
/// </summary>
public sealed class PictureSetOperation(IReadOnlyList<string> parents) : FileOperation
{
    public override string Title => "Rename picture sets";

    public List<string> Problems { get; } = [];
    public int Renamed { get; private set; }

    protected override void Execute()
    {
        // Links lead to files somewhere else, which nobody expects to be renamed here.
        var sets = parents.SelectMany(p => NativeFind.List(p, Token)).Where(i => i is { IsDirectory: true, IsLink: false }).ToList();
        SetTotals(sets.Count, 0);
        foreach (string parent in parents) Touch(parent);
        foreach (FileItem set in sets)
        {
            Checkpoint();
            BeginFile(set.FullPath, 0);
            try { Tidy(set); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Problems.Add($"{set.Name}: {e.Message}"); }
            EndFile();
        }
    }

    private void Tidy(FileItem set)
    {
        var content = NativeFind.List(set.FullPath, Token);
        if (content is [{ IsDirectory: true, IsLink: false, Name: "images" } images])
        {
            foreach (FileItem file in NativeFind.List(images.FullPath, Token).Where(f => !f.IsDirectory)) File.Move(PathUtil.Extended(file.FullPath), PathUtil.Extended(Path.Combine(set.FullPath, file.Name)));
            if (NativeFind.List(images.FullPath, Token).Count == 0) Directory.Delete(PathUtil.Extended(images.FullPath));
            content = NativeFind.List(set.FullPath, Token);
        }

        var files = content.Where(i => !i.IsDirectory).ToList();
        if (files.Count > 0 && files.All(PictureSets.IsImage))
        {
            var rows = PictureSets.PadNumbers(files);
            if (rows.Any(r => r.Error is not null)) Problems.Add($"{set.Name}: the numbers were left alone, as two images would get the same name");
            else Problems.AddRange(RenameEngine.Execute(rows).Errors);
        }

        if (PictureSets.DirectoryName(set.Name) is { } name)
        {
            Directory.Move(PathUtil.Extended(set.FullPath), PathUtil.Extended(Path.Combine(Path.GetDirectoryName(set.FullPath)!, name)));
            Renamed++;
        }
        else if (!PictureSets.IsFinished(set.Name)) Problems.Add($"{set.Name}: no title, [site] and date in this name");
    }
}
