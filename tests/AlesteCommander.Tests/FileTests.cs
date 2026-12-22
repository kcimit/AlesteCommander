using System.IO;
using AlesteCommander.Core.Files;

namespace AlesteCommander.Tests;

public class FileTests
{
    [Theory]
    [InlineData("photo.JPG", "*.jpg;*.png", true)]
    [InlineData("photo.gif", "*.jpg;*.png", false)]
    [InlineData("readme", "*.*", true)]
    [InlineData("readme", "*.", true)]
    [InlineData("readme.md", "*.", false)]
    [InlineData("a_DxO.jpg", "*_DxO.jpg", true)]
    [InlineData("thumb1.jpg", "*.jpg|thumb*", false)]
    [InlineData("x1.txt", "x?.txt", true)]
    [InlineData("anything", "", true)]
    public void Masks_match_like_double_commander(string name, string mask, bool expected) =>
        Assert.Equal(expected, MaskSet.Parse(mask).Matches(name));

    [Theory]
    [InlineData(174, "174")]
    [InlineData(1023, "1023")]
    [InlineData(1536, "1.5 K")]
    [InlineData(30064771072, "28.0 G")]
    [InlineData(-1, "")]
    public void Sizes_use_the_float_style(long bytes, string expected) => Assert.Equal(expected, SizeFormat.Format(bytes));

    [Theory]
    [InlineData(@"c:\", null)]
    [InlineData(@"c:\temp", @"c:\")]
    [InlineData(@"c:\temp\x\", @"c:\temp")]
    [InlineData(@"\\server\share", @"\\server")]
    [InlineData(@"\\server", @"\\<Network>")]
    [InlineData(@"\\<Network>", @"\\")]
    [InlineData(@"\\", null)]
    public void Parent_stops_at_roots(string path, string? expected) => Assert.Equal(expected, PathUtil.Parent(path));

    [Theory]
    [InlineData(@"c:\a\b", @"c:\a", true)]
    [InlineData(@"c:\A", @"c:\a\", true)]
    [InlineData(@"c:\ab", @"c:\a", false)]
    public void Inside_compares_whole_names(string path, string directory, bool expected) =>
        Assert.Equal(expected, PathUtil.IsInside(path, directory));

    [Fact]
    public void Network_lists_known_computers_and_their_shares()
    {
        Assert.Equal((@"\\", @"\\", @"\\pc"), (PathUtil.Normalize("//"), PathUtil.Normalize(@"\\\"), PathUtil.Normalize(@"\\pc\")));
        Assert.True(PathUtil.IsNetwork(@"\\") && PathUtil.IsRoot(@"\\") && PathUtil.IsInside(@"\\pc\x", @"\\"));
        Assert.False(PathUtil.IsNetwork(@"\") || PathUtil.IsNetwork(@"\\pc") || PathUtil.IsServer(@"\\"));

        Assert.True(NetworkPlaces.Remember([@"\\aleste-test\share\deep", @"c:\x", @"\\?\c:\x"]));
        Assert.False(NetworkPlaces.Remember([@"\\ALESTE-TEST"]));
        Listing network = ListingService.List(Places.Network);
        Assert.Equal((Places.Network, LocationKind.Server), (network.Path, network.Kind));
        FileItem computer = network.Items.Single(i => i.Name == "aleste-test");
        Assert.Equal((@"\\aleste-test", true), (computer.FullPath, computer.IsDirectory));
        Assert.DoesNotContain(network.Items, i => i.Name is "?" or "");
        Assert.Equal(@"\\", network.Items.Single(i => i.IsParent).FullPath);

        Listing shares = ListingService.List(@"\\localhost");
        Assert.Equal(Places.Network, shares.Items.Single(i => i.IsParent).FullPath);
        Assert.Contains(ListingService.List(Places.Network).Items, i => i.Name == "localhost");
    }

    [Theory]
    [InlineData(@"\\pc\share", 1326, true)]
    [InlineData(@"\\pc", 5, true)]
    [InlineData(@"\\pc\share\private", 5, false)]
    [InlineData(@"c:\x", 5, false)]
    [InlineData(@"\\pc\share", 53, false)]
    public void Only_a_failed_logon_asks_for_a_password(string path, int error, bool expected) =>
        Assert.Equal(expected, NetworkPlaces.NeedsLogon(path, NativeFind.IoError(error, path)));

    [Fact]
    public void Listing_reports_names_sizes_attributes_and_parent()
    {
        using var temp = new TempDirectory();
        temp.File("a.txt", "12345");
        temp.File(".gitignore");
        temp.Dir("sub.dir");
        File.SetAttributes(temp["a.txt"], FileAttributes.ReadOnly | FileAttributes.Hidden);

        Listing listing = ListingService.List(temp.Path);
        Assert.Equal(LocationKind.Disk, listing.Kind);
        Assert.Equal(4, listing.Items.Count);
        FileItem file = listing.Items.Single(i => i.Name == "a.txt");
        Assert.Equal(("a", "txt", 5L, "rh"), (file.BaseName, file.Extension, file.Length, file.AttributeText));
        Assert.Equal(File.GetLastWriteTime(temp["a.txt"]), file.Modified);
        Assert.Equal((".gitignore", ""), (listing.Items.Single(i => i.Name == ".gitignore").BaseName, listing.Items.Single(i => i.Name == ".gitignore").Extension));
        Assert.Equal("sub.dir", listing.Items.Single(i => i.IsDirectory && !i.IsParent).BaseName);
        Assert.Equal(Path.GetDirectoryName(temp.Path), listing.Items.Single(i => i.IsParent).FullPath);
    }

    [Fact]
    public void Missing_directory_throws() =>
        Assert.ThrowsAny<IOException>(() => ListingService.List(@"c:\does-not-exist-" + Guid.NewGuid()));

    [Fact]
    public void Wildcards_are_not_expanded_when_looking_up_a_path()
    {
        using var temp = new TempDirectory();
        temp.File("a.txt");
        Assert.Null(NativeFind.Get(temp["*.txt"]));
        Assert.NotNull(NativeFind.Get(temp["a.txt"]));
    }

    [Fact]
    public void Junctions_are_links_and_flat_view_does_not_follow_them()
    {
        using var temp = new TempDirectory();
        temp.File(@"real\one.txt");
        temp.Junction("link", temp["real"]);
        Assert.True(NativeFind.Get(temp["link"])!.IsLink);

        Listing flat = ListingService.ListFlat(temp.Path, null, null, default);
        Assert.Equal([@"real\one.txt"], flat.Items.Where(i => !i.IsParent).Select(i => i.Name));
        Assert.Equal((4L, 1, 2), ListingService.Measure(temp.Path, default));
    }

    [Fact]
    public void Sorting_keeps_parent_and_directories_on_top()
    {
        FileItem Make(string name, long size, bool directory = false) => new()
        {
            Name = name, FullPath = @"c:\" + name, Length = size, Attributes = directory ? FileAttributes.Directory : FileAttributes.Normal,
        };
        List<FileItem> items = [Make("b.txt", 1), Make("Zoo", 0, true), FileItem.Parent(@"c:\", 0, 0), Make("_x.txt", 5), Make("A.zip", 3), Make("alpha", 0, true)];

        FileSorter.Sort(items, new SortSpec(SortField.Name, false));
        Assert.Equal(["..", "alpha", "Zoo", "_x.txt", "A.zip", "b.txt"], items.Select(i => i.Name));
        FileSorter.Sort(items, new SortSpec(SortField.Name, true));
        Assert.Equal(["..", "Zoo", "alpha", "b.txt", "A.zip", "_x.txt"], items.Select(i => i.Name));
        FileSorter.Sort(items, new SortSpec(SortField.Size, true));
        Assert.Equal(["..", "alpha", "Zoo", "_x.txt", "A.zip", "b.txt"], items.Select(i => i.Name));
    }

    /// <summary>As Windows and Double Commander do it. .NET would put "_" first.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Signs_come_before_digits_and_letters(bool natural)
    {
        string longName = new('x', 250);
        foreach (int copies in new[] { 1, 2000 }) // many are sorted in another way
        {
            string[] expected = ["!a", "#recycle", "$x", "(b)", ".git", "@eaDir", "[x]", "_a", "_b", "1999", "ab", "Photos", longName];
            var items = expected.Reverse().SelectMany(n => Enumerable.Repeat(new FileItem { Name = n, FullPath = @"c:\" + n, Attributes = FileAttributes.Directory }, copies)).ToList();
            FileSorter.Sort(items, default, natural);
            Assert.Equal(expected, items.Select(i => i.Name).Distinct());
        }
    }

    [Fact]
    public void Descriptions_survive_a_round_trip()
    {
        using var temp = new TempDirectory();
        Descriptions.Write(temp.Path, "my file.txt", "first\nsecond – ünïcode");
        Descriptions.Write(temp.Path, "b.txt", "other");
        Assert.Equal("first\nsecond – ünïcode", Descriptions.Read(temp.Path)["my file.txt"]);
        Descriptions.Write(temp.Path, "my file.txt", "");
        Descriptions.Write(temp.Path, "b.txt", "");
        Assert.False(File.Exists(temp[Descriptions.FileName]));
    }
}
