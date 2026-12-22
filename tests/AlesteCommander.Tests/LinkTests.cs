using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AlesteCommander.Controls;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Search;
using AlesteCommander.Core.Sync;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;

namespace AlesteCommander.Tests;

/// <summary>Windows signs in by itself on every computer that a link leads to, and nobody has chosen the files that a program finds in a directory.</summary>
public sealed class LinkTests
{
    /// <summary>A link to another computer, as a file. Making a real one needs a privilege, so this is a junction.</summary>
    private static FileItem Away(TempDirectory temp, string name) => ChecksumTests.AsLink(temp.MadeUpJunction(name, @"\??\UNC\192.0.2.1\share"));

    [Fact]
    public async Task Searching_for_a_text_does_not_follow_links_to_other_computers()
    {
        using var temp = new TempDirectory();
        var engine = new SearchEngine(new SearchQuery { StartPath = temp.Dir("empty"), Text = "needle" });
        long now = DateTime.UtcNow.Ticks;
        Assert.False(engine.Matches(Away(temp, "a.txt"), now, default));
        Assert.False(engine.Matches(Away(temp, "b.txt"), now, default));
        Assert.True(engine.Matches(ChecksumTests.AsLink(temp.File("c.txt", "a needle")), now, default));
        await engine.RunAsync(default);
        Assert.Equal($@"Links to other computers were not looked into: ""{temp["a.txt"]}"" leads to ""\\192.0.2.1\share"", and 1 more", engine.Problems.Single());
    }

    [Fact]
    public void Comparing_does_not_follow_links_to_other_computers()
    {
        using var temp = new TempDirectory();
        FileItem away = Away(temp, "a.txt"), here = NativeFind.Get(temp.File("b.txt", ""))!;
        foreach (var (a, b) in new[] { (away, here), (here, away) })
            Assert.Equal($@"the link ""{away.FullPath}"" leads to ""\\192.0.2.1\share"": on another computer", Assert.Throws<IOException>(() => DirectoryComparer.SameContent(a, b, default)).Message);
        Assert.Empty(FileMatcher.Find([here], [away], MatchMode.Content, default));
        Assert.True(DirectoryComparer.SameContent(here, ChecksumTests.AsLink(temp.File("c.txt", "")), default));
    }

    [Theory]
    [InlineData("zip", false, "docs docs/b.txt", 1)]
    [InlineData("zip", true, "docs docs/a.txt docs/b.txt", 0)]
    [InlineData("tar", false, "docs docs/b.txt", 1)]
    public void Links_to_other_computers_are_only_packed_on_request(string format, bool connects, string packed, int skipped)
    {
        using var temp = new TempDirectory();
        temp.File(@"docs\b.txt", "b");
        string link = temp.File(@"docs\a.txt", "a"), archive = temp["x." + format];
        var prompts = new FakePrompts { Connects = connects };
        PackOperation operation = Run.Ok(new PackOperation([temp["docs"]], archive, format, CompressionLevel.Fastest, deleteSources: !connects)
        {
            Prompts = prompts, Ask = _ => null, Target = _ => @"\\evil\share\a.txt",
            List = (directory, ct) => [.. NativeFind.List(directory, ct).Select(i => i.FullPath == link ? ChecksumTests.AsLink(link) : i)],
            Get = path =>
            {
                if (!path.StartsWith(@"\\")) return path == link ? ChecksumTests.AsLink(link) : NativeFind.Get(path);
                Assert.True(connects, path);
                return new FileItem { Name = PathUtil.FileName(path), FullPath = path };
            },
        });
        Assert.Equal(packed, string.Join(' ', Core.Archives.ArchiveCatalog.Get(archive, default).Select(e => e.Path.Replace('\\', '/')).Order(StringComparer.Ordinal)));
        Assert.Equal((skipped, @"\\evil\share"), (operation.Skipped, prompts.Places.Single()));
        // Sources are only deleted when all of them are in the archive.
        Assert.True(File.Exists(temp[@"docs\b.txt"]));
    }

    /// <summary>Packs "docs", in which a.txt leads to \\nas and from there to \\archive, and maybe back again.</summary>
    internal static PackOperation Chain(TempDirectory temp, FakePrompts prompts, bool isCircle = false, bool deleteSources = false)
    {
        temp.File(@"docs\b.txt", "b");
        string link = temp.File(@"docs\a.txt", "a");
        return new PackOperation([temp["docs"]], temp["x.zip"], "zip", CompressionLevel.Fastest, deleteSources: deleteSources)
        {
            Prompts = prompts, Ask = _ => null, Target = path => path.StartsWith(@"\\nas") ? @"\\archive\docs\a.txt" : @"\\nas\docs\a.txt",
            List = (directory, ct) => [.. NativeFind.List(directory, ct).Select(i => i.FullPath == link ? ChecksumTests.AsLink(link) : i)],
            Get = path => path == link || path == @"\\nas\docs\a.txt" || (isCircle && path == @"\\archive\docs\a.txt") ? ChecksumTests.AsLink(path)
                : path.StartsWith(@"\\") ? new FileItem { Name = PathUtil.FileName(path), FullPath = path } : NativeFind.Get(path),
        };
    }

    /// <summary>A file was missing in the archive without a word when its link led on to a computer that was not in the question.</summary>
    [Theory]
    [InlineData(null, false, "docs/a.txt docs/b.txt", null)]
    [InlineData(@"\\archive\docs", false, "docs/b.txt", @"leads to ""\\archive\docs\a.txt"": on another computer")]
    [InlineData(null, true, "docs/b.txt", "too many links lead to each other")]
    public void All_computers_on_the_way_are_asked_about(string? refused, bool isCircle, string packed, string? leftOut)
    {
        using var temp = new TempDirectory();
        var prompts = new FakePrompts { Connects = true, Refused = refused };
        PackOperation operation = Run.Ok(Chain(temp, prompts, isCircle, deleteSources: leftOut is not null));
        Assert.Equal([@"\\nas\docs", @"\\archive\docs"], prompts.Places); // each of them once
        Assert.Equal("docs " + packed, string.Join(' ', Core.Archives.ArchiveCatalog.Get(temp["x.zip"], default).Select(e => e.Path.Replace('\\', '/')).Order(StringComparer.Ordinal)));
        Assert.Equal(leftOut is null ? 0 : 1, operation.Skipped);
        if (leftOut is null) Assert.Empty(operation.LeftOut);
        else Assert.Contains(leftOut, operation.LeftOut.Single());
        Assert.True(File.Exists(temp[@"docs\b.txt"])); // nothing is deleted when something is missing
    }

    [Fact]
    public void Comments_are_not_read_through_links_to_other_computers()
    {
        using var temp = new TempDirectory();
        temp.MadeUpJunction("descript.ion", @"\??\UNC\192.0.2.1\share");
        Assert.Contains("on another computer", Assert.Throws<IOException>(() => Descriptions.Read(temp.Path)).Message);
        Assert.Throws<IOException>(() => Descriptions.Write(temp.Path, "a.txt", "x"));
    }

    /// <summary>A link that has the name of a temporary file would lead what is written there elsewhere.</summary>
    [Fact]
    public void Archives_and_files_from_them_are_not_written_through_links()
    {
        using var temp = new TempDirectory();
        string archive = temp["x.zip"], other = temp.File("other", "mine");
        void Pack(string file) => Run.Ok(new PackOperation([file], archive, "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        foreach (string file in new[] { temp.File("a.txt", "a"), temp.File("b.txt", "b") }) // the second one is added to the first
        {
            temp.HardLink("x.zip.~tmp", other);
            Pack(file);
            Assert.Equal("mine", File.ReadAllText(other));
        }
        temp.Dir("out");
        temp.HardLink(@"out\a.txt.~tmp", other);
        Run.Ok(new ExtractOperation(archive, null, "", temp["out"]) { Prompts = new FakePrompts() });
        Assert.Equal(("mine", "a", "b"), (File.ReadAllText(other), File.ReadAllText(temp[@"out\a.txt"]), File.ReadAllText(temp[@"out\b.txt"])));
    }
}

[Collection("ui")]
public sealed class LinkWindowTests(UiThread ui)
{
    private const string Away = @"\??\UNC\192.0.2.1\share";

    [Fact]
    public Task Files_that_are_missing_in_an_archive_are_named() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        await test.Main.Operations.Start(LinkTests.Chain(test.Temp, new FakePrompts { Connects = true, Refused = @"\\archive\docs" }, deleteSources: true));
        MessageDialog note = await Ui.Window<MessageDialog>();
        string text = string.Join(' ', Ui.All<System.Windows.Controls.TextBlock>(note).Select(t => t.Text));
        Assert.Contains("One file is not in the archive. Therefore no originals were deleted.", text);
        Assert.Contains(test.Temp[@"docs\a.txt"], text);
        await Ui.Click(note, "OK");
    });

    private static byte[]? Pixels(FileItem item)
    {
        if (IconCache.Get(item) is not BitmapSource icon) return null;
        var image = new FormatConvertedBitmap(icon, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        return pixels;
    }

    /// <summary>To read the icon of a program, Windows opens it.</summary>
    [Fact]
    public Task Icons_are_not_read_through_links_to_other_computers() => ui.Run(async () =>
    {
        using var temp = new TempDirectory();
        FileItem unknown = new() { Name = "x", FullPath = @"c:\x" }, program = new() { Name = "x.exe", FullPath = @"c:\x.exe", InnerPath = "x.exe" };
        await Ui.Until(() => Pixels(unknown) is { } blank && Pixels(program) is { } icon && !icon.SequenceEqual(blank), "the icon of all programs");
        FileItem away = ChecksumTests.AsLink(temp.MadeUpJunction("setup.exe", Away)), near = ChecksumTests.AsLink(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
        await Ui.Until(() => Pixels(away) is { } icon && icon.SequenceEqual(Pixels(program)!), "the same icon for the link");
        await Ui.Until(() => Pixels(near) is { } icon && !icon.SequenceEqual(Pixels(program)!) && !icon.SequenceEqual(Pixels(unknown)!), "the own icon behind a link on this computer");
    });

    [Fact]
    public Task Quick_view_does_not_open_links_to_other_computers() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { temp.MadeUpJunction(@"left\away", Away); temp.Junction(@"left\near", temp.Dir("near")); });
        MainWindow main = test.Main;
        var measured = new List<string>();
        main.Left_.MeasureDirectory = (path, _) => { lock (measured) measured.Add(Path.GetFileName(path)); return default; };
        main.Active.SelectName("away");
        await test.Press("Ctrl+Q");
        ViewerControl View() => (ViewerControl)main.Right_.PreviewHost.Child;
        await Ui.Until(() => View().Status.Contains(@"leads to ""\\192.0.2.1\share"": on another computer"), "the reason");
        main.Active.SelectName("near");
        await Ui.Until(() => View().Status.StartsWith("near    "), "the size of the other one");
        Assert.Equal(["near"], measured);
        await test.Press("Ctrl+Q");
    });
}
