using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using AlesteCommander.Core.Archives;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Tests;

/// <summary>Deleting after packing, links in tar files and the names in zip files of other programs.</summary>
public class ArchiveTests
{
    private static PackOperation PackAndDelete(IOperationPrompts prompts, string archive, params string[] sources) =>
        new(sources, archive, "zip", CompressionLevel.Fastest, deleteSources: true) { Prompts = prompts };

    [Fact]
    public void Nothing_is_deleted_when_the_archive_lies_among_the_packed_files()
    {
        using var temp = new TempDirectory();
        string photo = temp.File(@"photos\a.jpg");
        PackOperation operation = PackAndDelete(new FakePrompts(), temp[@"photos\photos.zip"], temp["photos"]);
        operation.Run();
        Assert.Equal(OperationState.Failed, operation.State);
        Assert.Contains("would lie in \"photos\"", operation.Error!.Message);
        Assert.True(File.Exists(photo));

        // Packing a zip file into itself.
        Run.Ok(new PackOperation([photo], temp["own.zip"], "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        PackAndDelete(new FakePrompts(), temp["own.zip"], temp["own.zip"]).Run();
        Assert.True(File.Exists(temp["own.zip"]));
    }

    /// <summary>Uses a question of the deletion to change files behind its back.</summary>
    private sealed class Meddler(Action meddle) : IOperationPrompts
    {
        public List<string> Errors { get; } = [];
        public ErrorChoice OnError(FileOperation operation, string message, string path) { Errors.Add(message); return ErrorChoice.Skip; }
        public (ConflictChoice, string?) OnConflict(FileOperation operation, Conflict conflict) => (ConflictChoice.Cancel, null);
        public ProtectedChoice OnWriteProtected(FileOperation operation, string path) { meddle(); return ProtectedChoice.Yes; }
        public bool MayChangeProtected(FileOperation operation, string archive) => false;
        public string? AskPassword(FileOperation operation, string archive) => null;
    }

    [Fact]
    public void Only_what_was_packed_is_deleted()
    {
        using var temp = new TempDirectory();
        File.SetAttributes(temp.File(@"src\0.txt"), FileAttributes.ReadOnly);
        temp.File(@"src\sub\changed.txt", "old");
        temp.File(@"src\gone\c.txt");
        temp.Dir(@"src\empty");
        var prompts = new Meddler(() =>
        {
            temp.File(@"src\new.txt");
            temp.File(@"src\sub\changed.txt", "newer");
        });
        Run.Ok(PackAndDelete(prompts, temp["a.zip"], temp["src"]));
        Assert.Contains("has changed since it was packed", Assert.Single(prompts.Errors));
        Assert.Equal(["new.txt", @"sub\changed.txt"], Directory.EnumerateFiles(temp["src"], "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(temp["src"], f)).Order());
        Assert.Equal(["sub"], Directory.GetDirectories(temp["src"]).Select(Path.GetFileName));

        Run.Ok(PackAndDelete(new FakePrompts(), temp["b.zip"], temp["src"]));
        Assert.False(Directory.Exists(temp["src"]));
    }

    [Fact]
    public void Cancel_ends_the_deletion_after_packing()
    {
        using var temp = new TempDirectory();
        string held = temp.File(@"one\held.txt"), other = temp.File(@"two\other.txt");
        using var program = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        PackOperation operation = PackAndDelete(new FakePrompts { ErrorAnswer = ErrorChoice.Cancel }, temp["a.zip"], temp["one"], temp["two"]);
        operation.Run();
        Assert.Equal(OperationState.Cancelled, operation.State);
        Assert.True(File.Exists(held) && File.Exists(other));
        Assert.Contains(@"two\other.txt", ArchiveCatalog.Get(temp["a.zip"]).Select(e => e.Path));
    }

    private static Dictionary<string, string> Contents(TempDirectory temp, string archive)
    {
        string target = temp["x-" + Guid.NewGuid().ToString("N")[..6]];
        Run.Ok(new ExtractOperation(archive, null, "", target) { Prompts = new FakePrompts() });
        return Directory.GetFiles(target, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(target, f), File.ReadAllText);
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("7z")]
    public void Files_of_the_same_name_do_not_replace_each_other(string format)
    {
        using var temp = new TempDirectory();
        string archive = temp["a." + format];
        // As in search results. One of them already has the name that a number would lead to.
        string[] sources = [temp.File(@"p\x.txt", "first"), temp.File(@"q\X.txt", "second"), temp.File(@"r\x (2).txt", "third"), temp.File(@"s\x.txt", "fourth"), temp.File(@"p\set 1.5\in.txt", "p"), temp.File(@"q\set 1.5\in.txt", "q")];
        string[] items = [.. sources[..4], temp[@"p\set 1.5"], temp[@"q\set 1.5"], sources[0]];
        Run.Ok(new PackOperation(items, archive, format, CompressionLevel.Fastest, deleteSources: true) { Prompts = new FakePrompts() });
        Assert.DoesNotContain(sources, File.Exists);
        Assert.Equal(new Dictionary<string, string>
        {
            ["x.txt"] = "first", ["X (3).txt"] = "second", ["x (2).txt"] = "third", ["x (4).txt"] = "fourth", [@"set 1.5\in.txt"] = "p", [@"set 1.5 (2)\in.txt"] = "q",
        }.OrderBy(p => p.Value), Contents(temp, archive).OrderBy(p => p.Value));
    }

    [Fact]
    public void A_number_does_not_replace_what_is_in_the_zip_file()
    {
        using var temp = new TempDirectory();
        string archive = temp["a.zip"];
        Run.Ok(new PackOperation([temp.File("y (2).txt", "old")], archive, "zip", CompressionLevel.Fastest, "docs") { Prompts = new FakePrompts() });
        Run.Ok(new PackOperation([temp.File(@"p\y.txt", "1"), temp.File(@"q\y.txt", "2")], archive, "zip", CompressionLevel.Fastest, "docs") { Prompts = new FakePrompts() });
        Assert.Equal([(@"docs\y (2).txt", "old"), (@"docs\y (3).txt", "2"), (@"docs\y.txt", "1")], Contents(temp, archive).Select(p => (p.Key, p.Value)).Order());
    }

    [Fact]
    public void A_file_that_cannot_be_read_keeps_its_old_version_in_the_zip_file()
    {
        using var temp = new TempDirectory();
        string file = temp.File("a.txt", "old"), other = temp.File("b.txt", "b"), archive = temp["a.zip"];
        Run.Ok(new PackOperation([file], archive, "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        File.WriteAllText(file, "new");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(1, Run.Ok(new PackOperation([file, other], archive, "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip }, Policy = ConflictChoice.OverwriteAll }).Skipped);
        Assert.Equal(("old", "b"), (Contents(temp, archive)["a.txt"], Contents(temp, archive)["b.txt"]));
        Run.Ok(new PackOperation([file], archive, "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll });
        Assert.Equal("new", Contents(temp, archive)["a.txt"]);
    }

    [Fact]
    public void Write_protected_zip_files_are_changed_after_a_question()
    {
        using var temp = new TempDirectory();
        string first = temp.File("a.txt", "a"), second = temp.File("b.txt", "b"), archive = temp["a.zip"];
        Run.Ok(new PackOperation([first], archive, "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        const FileAttributes both = FileAttributes.ReadOnly | FileAttributes.Hidden;
        File.SetAttributes(archive, both);
        // What an earlier version left behind.
        File.SetAttributes(temp.File("a.zip.~tmp"), FileAttributes.ReadOnly);

        var no = new FakePrompts();
        foreach (FileOperation operation in new FileOperation[] { new PackOperation([second], archive, "zip", CompressionLevel.Fastest, deleteSources: true) { Prompts = no }, new ZipDeleteOperation(archive, ["a.txt"]) { Prompts = no } })
        {
            operation.Run();
            Assert.Equal(OperationState.Cancelled, operation.State);
        }
        Assert.Equal(2, no.Protected);
        Assert.True(File.Exists(second));
        Assert.Equal(["a.txt"], Contents(temp, archive).Keys);

        var yes = new FakePrompts { ProtectedAnswer = ProtectedChoice.Yes };
        Run.Ok(new PackOperation([second], archive, "zip", CompressionLevel.Fastest) { Prompts = yes });
        Run.Ok(new ZipDeleteOperation(archive, ["a.txt"]) { Prompts = yes });
        Assert.Equal(["b.txt"], Contents(temp, archive).Keys);
        Assert.Equal(both, File.GetAttributes(archive) & both);
        Assert.False(File.Exists(archive + ".~tmp"));
    }

    [Fact]
    public void Links_in_tar_files_become_copies()
    {
        using var temp = new TempDirectory();
        string archive = temp["linux.tar"];
        using (var tar = new TarWriter(File.Create(archive)))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "d/first.txt") { DataStream = new MemoryStream("sixteen bytes ok"u8.ToArray()) });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "d/second.txt") { LinkName = "d/first.txt" });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "third.txt") { LinkName = "d/second.txt" });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "d/outside.txt") { LinkName = "/etc/passwd" });
        }
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        ExtractOperation operation = Run.Ok(new ExtractOperation(archive, null, "", temp["all"]) { Prompts = prompts });
        foreach (string name in new[] { @"d\first.txt", @"d\second.txt", "third.txt" }) Assert.Equal("sixteen bytes ok", File.ReadAllText(temp["all\\" + name]));
        Assert.Equal(1, operation.Skipped);
        Assert.Contains("/etc/passwd", Assert.Single(prompts.Errors).Replace('\\', '/'));
        Assert.False(File.Exists(temp[@"all\d\outside.txt"]));

        // The file with the data is not among the chosen ones.
        Run.Ok(new ExtractOperation(archive, [@"d\second.txt", "third.txt"], "", temp["some"]) { Prompts = new FakePrompts() });
        Assert.Equal(["sixteen bytes ok", "sixteen bytes ok"], Directory.GetFiles(temp["some"], "*", SearchOption.AllDirectories).Select(File.ReadAllText));
    }

    [Theory]
    [InlineData("OEM")]
    [InlineData("UTF-8")]
    [InlineData("UTF-8 without the flag")]
    public void Names_in_zip_files_of_other_programs_are_understood(string kind)
    {
        using var temp = new TempDirectory();
        const string name = "Grüße.txt";
        if (TextEncoding.Oem.GetString(TextEncoding.Oem.GetBytes(name)) != name) return; // no umlauts in the code page of this computer
        string archive = temp["old.zip"];
        Encoding encoding = kind switch { "OEM" => TextEncoding.Oem, "UTF-8" => new UTF8Encoding(false), _ => Encoding.Latin1 };
        string stored = kind == "UTF-8 without the flag" ? Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name)) : name;
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create, encoding))
            foreach (string entry in new[] { stored, "./docs/" + stored, "plain.txt" })
                using (var writer = new StreamWriter(zip.CreateEntry(entry).Open())) writer.Write("old");

        Assert.Equal([name, @"docs\" + name, "plain.txt"], ArchiveCatalog.Get(archive).Where(e => !e.IsDirectory).Select(e => e.Path));
        Run.Ok(new ExtractOperation(archive, null, "", temp["x"]) { Prompts = new FakePrompts() });
        Assert.Equal("old", File.ReadAllText(temp[@"x\docs\" + name]));

        // A newer version replaces the entry and is no second one of the same name.
        Run.Ok(new PackOperation([temp.File(name, "new")], archive, "zip", CompressionLevel.Fastest, "docs") { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll });
        Assert.Equal(3, ArchiveCatalog.Get(archive).Count(e => !e.IsDirectory));
        Run.Ok(new ExtractOperation(archive, [@"docs\" + name], "docs", temp["y"]) { Prompts = new FakePrompts() });
        Assert.Equal("new", File.ReadAllText(temp[@"y\" + name]));

        Run.Ok(new ZipDeleteOperation(archive, [name, "docs"]) { Prompts = new FakePrompts() });
        Assert.Equal(["plain.txt"], ArchiveCatalog.Get(archive).Select(e => e.Path));
        var missing = new ZipDeleteOperation(archive, [name]) { Prompts = new FakePrompts() };
        missing.Run();
        Assert.Equal(OperationState.Failed, missing.State);
    }

    [Theory]
    [InlineData(ConflictChoice.Overwrite, "new", "", false)]
    [InlineData(ConflictChoice.Skip, "old", "", true)]
    [InlineData(ConflictChoice.OverwriteOlder, "old", "", true)] // it is newer in the archive
    [InlineData(ConflictChoice.OverwriteOtherSize, "old", "", true)]
    [InlineData(ConflictChoice.RenameAll, "old", "a (3).txt", false)]
    [InlineData(ConflictChoice.Rename, "old", "other.txt", false)]
    public void Files_that_a_zip_file_holds_already_are_asked_about(ConflictChoice answer, string expected, string added, bool stays)
    {
        using var temp = new TempDirectory();
        string archive = temp["a.zip"], source = temp.File("a.txt", "old");
        temp.File("a (2).txt", "2"); temp.File("b.txt", "b");
        Run.Ok(new PackOperation([source, temp["a (2).txt"]], archive, "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        File.WriteAllText(source, "new");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddDays(-1));

        var prompts = new FakePrompts { ConflictAnswer = answer, NewName = "other.txt" };
        Run.Ok(new PackOperation([source, temp["b.txt"]], archive, "zip", CompressionLevel.Fastest, "", deleteSources: true) { Prompts = prompts });
        Assert.Equal(1, prompts.Conflicts);
        string Read(string name) { using ZipArchive zip = ZipFile.OpenRead(archive); using var reader = new StreamReader(zip.GetEntry(name)!.Open()); return reader.ReadToEnd(); }
        Assert.Equal((expected, "b"), (Read("a.txt"), Read("b.txt")));
        if (added.Length > 0) Assert.Equal("new", Read(added));
        Assert.Equal((stays, false), (File.Exists(source), File.Exists(temp["b.txt"])));
        Assert.Equal(added.Length > 0 ? 4 : 3, ArchiveCatalog.Get(archive).Count);
    }

    [Fact]
    public void Files_of_another_size_are_replaced_in_a_zip_file_and_from_it()
    {
        using var temp = new TempDirectory();
        string archive = temp["a.zip"], same = temp.File(@"src\same.txt", "111"), other = temp.File(@"src\other.txt", "111");
        Run.Ok(new PackOperation([same, other], archive, "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        File.WriteAllText(same, "222");
        File.WriteAllText(other, "2222");
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.OverwriteOtherSize };
        Run.Ok(new PackOperation([same, other], archive, "zip", CompressionLevel.Fastest) { Prompts = prompts });
        Assert.Equal(1, prompts.Conflicts);
        temp.File(@"x\same.txt", "333"); temp.File(@"x\other.txt", "333");
        Run.Ok(new ExtractOperation(archive, null, "", temp["x"]) { Prompts = prompts });
        Assert.Equal((2, "333", "2222"), (prompts.Conflicts, File.ReadAllText(temp[@"x\same.txt"]), File.ReadAllText(temp[@"x\other.txt"])));
        Run.Ok(new ExtractOperation(archive, null, "", temp["y"]) { Prompts = prompts });
        Assert.Equal("111", File.ReadAllText(temp[@"y\same.txt"])); // the archive has kept it
    }

    /// <summary>A zip file keeps times only to two seconds, so nearly every file is a little newer than its own copy in there.</summary>
    [Fact]
    public void Files_that_have_not_changed_are_not_older_in_a_zip_file()
    {
        using var temp = new TempDirectory();
        string archive = temp["a.zip"], same = temp.File("same.txt", "same"), changed = temp.File("changed.txt", "old");
        var time = new DateTime(2026, 1, 2, 3, 4, 5, 700, DateTimeKind.Utc);
        foreach (string file in new[] { same, changed }) File.SetLastWriteTimeUtc(file, time);
        PackOperation Pack(FakePrompts prompts, params string[] files) => new(files, archive, "zip", CompressionLevel.Fastest) { Prompts = prompts };
        Run.Ok(Pack(new FakePrompts(), same, changed));
        byte[] before = File.ReadAllBytes(archive);
        var older = new FakePrompts { ConflictAnswer = ConflictChoice.OverwriteOlder };
        Run.Ok(Pack(older, same, changed));
        Assert.Equal((1, true), (older.Conflicts, before.AsSpan().SequenceEqual(File.ReadAllBytes(archive))));

        // Another length tells that it is another version, however short the time.
        File.WriteAllText(changed, "newer");
        File.SetLastWriteTimeUtc(changed, time.AddSeconds(1));
        Run.Ok(Pack(older, same, changed));
        using ZipArchive zip = ZipFile.OpenRead(archive);
        Assert.Equal(("newer".Length, "same".Length), ((int)zip.GetEntry("changed.txt")!.Length, (int)zip.GetEntry("same.txt")!.Length));
    }

    [Fact]
    public void Nothing_happens_to_a_zip_file_when_all_files_are_skipped_or_the_question_is_cancelled()
    {
        using var temp = new TempDirectory();
        string archive = temp["a.zip"], source = temp.File("a.txt", "old");
        Run.Ok(new PackOperation([source], archive, "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        byte[] before = File.ReadAllBytes(archive);
        File.WriteAllText(source, "new");
        Run.Ok(new PackOperation([source], archive, "zip", CompressionLevel.Fastest, "", deleteSources: true) { Prompts = new FakePrompts(), Policy = ConflictChoice.SkipAll });
        var cancelled = new PackOperation([source], archive, "zip", CompressionLevel.Fastest, "", deleteSources: true) { Prompts = new FakePrompts() };
        cancelled.Run();
        Assert.Equal(OperationState.Cancelled, cancelled.State);
        Assert.Equal(before, File.ReadAllBytes(archive));
        Assert.Equal("new", File.ReadAllText(source));
    }

    private static PackOperation Append(string archive, string innerDirectory, params string[] sources) =>
        new(sources, archive, "zip", CompressionLevel.Fastest, innerDirectory) { Prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip }, Policy = ConflictChoice.OverwriteAll, LargeZip = 0 };

    /// <summary>What does not fit into the memory is written behind the old entries, and the tables of contents are joined.</summary>
    [Fact]
    public void Large_files_are_written_directly_into_a_zip_file()
    {
        using var temp = new TempDirectory();
        string archive = temp["a.zip"];
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            zip.Comment = "of the archive";
            foreach (string name in new[] { "first.txt", "docs/", "docs/old.txt", "docs/held.txt", "last.bin" })
            {
                ZipArchiveEntry entry = zip.CreateEntry(name, name == "last.bin" ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                (entry.Comment, entry.ExternalAttributes) = ("of " + name, name == "first.txt" ? 1 : 0);
                if (name.EndsWith('/')) continue;
                using var writer = new StreamWriter(entry.Open());
                writer.Write(name + new string('.', 3000));
            }
        }
        string large = temp.File(@"new\groß.bin", string.Concat(Enumerable.Range(0, 200_000))), old = temp.File(@"new\old.txt", "newer"), held = temp.File(@"new\held.txt", "newer");

        // Nothing is replaced.
        Run.Ok(Append(archive, "", large));
        Assert.Equal(["first.txt", @"docs\old.txt", @"docs\held.txt", "last.bin", "groß.bin"], ArchiveCatalog.Get(archive).Where(e => !e.IsDirectory).Select(e => e.Path));
        // Replaced entries leave no gap behind, and one that cannot be read keeps its old version.
        long before = new FileInfo(archive).Length;
        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.Equal(1, Run.Ok(Append(archive, "docs", old, held)).Skipped);
        Run.Ok(Append(archive, "", large, temp.Dir("empty")));
        Assert.InRange(new FileInfo(archive).Length, before - 500, before + 500);

        var contents = Contents(temp, archive);
        Assert.Equal(["docs\\held.txt", "docs\\old.txt", "first.txt", "groß.bin", "last.bin"], contents.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((File.ReadAllText(large), "newer", "docs/held.txt" + new string('.', 3000)), (contents["groß.bin"], contents[@"docs\old.txt"], contents[@"docs\held.txt"]));
        Assert.Equal(("first.txt" + new string('.', 3000), "last.bin" + new string('.', 3000)), (contents["first.txt"], contents["last.bin"]));
        using (ZipArchive zip = ZipFile.OpenRead(archive))
        {
            Assert.Equal("of the archive", zip.Comment);
            Assert.Equal(("of first.txt", 1), (zip.GetEntry("first.txt")!.Comment, zip.GetEntry("first.txt")!.ExternalAttributes));
            Assert.Equal(["first.txt", "docs/", "docs/held.txt", "last.bin", "docs/old.txt", "groß.bin", "empty/"], zip.Entries.Select(e => e.FullName));
        }
        Assert.False(File.Exists(archive + ".~tmp"));

        // Into an archive without any entry, and what was written this way can be changed in the usual one.
        ZipFile.Open(temp["empty.zip"], ZipArchiveMode.Create).Dispose();
        Run.Ok(Append(temp["empty.zip"], "x", old, held));
        Run.Ok(new ZipDeleteOperation(temp["empty.zip"], [@"x\old.txt"]) { Prompts = new FakePrompts() });
        Assert.Equal([@"x\held.txt"], Contents(temp, temp["empty.zip"]).Keys);
    }

    [Fact]
    public void Zip_files_behind_a_program_are_left_to_dotnet()
    {
        using var temp = new TempDirectory();
        Run.Ok(new PackOperation([temp.File("a.txt", "a")], temp["a.zip"], "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        File.WriteAllBytes(temp["b.zip"], [.. new byte[1000], .. File.ReadAllBytes(temp["a.zip"])]);
        using (FileStream file = File.OpenRead(temp["b.zip"])) Assert.Null(ZipDirectory.Read(file));
        byte[] before = File.ReadAllBytes(temp["b.zip"]);
        PackOperation operation = Append(temp["b.zip"], "", temp.File("b.txt", "b"));
        operation.Run();
        if (operation.State == OperationState.Completed) Assert.Equal(["a.txt", "b.txt"], Contents(temp, temp["b.zip"]).Keys);
        else Assert.Equal(before, File.ReadAllBytes(temp["b.zip"]));
        File.WriteAllText(temp["c.zip"], "no archive");
        using (FileStream file = File.OpenRead(temp["c.zip"])) Assert.Null(ZipDirectory.Read(file));
    }

    /// <summary>A zip file as other programs write it, with names that .NET takes as they are.</summary>
    private static string Zip(string path, params (string Name, string Text)[] files)
    {
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in files)
            using (var writer = new StreamWriter(zip.CreateEntry(name).Open())) writer.Write(text);
        return path;
    }

    [Fact]
    public void Files_whose_names_are_one_on_windows_do_not_replace_each_other()
    {
        using var temp = new TempDirectory();
        string archive = Zip(temp["a.zip"], ("README.txt", "1"), ("readme.txt", "2"), ("a:b.txt", "3"), ("a?b.txt", "4"), ("twice.txt", "5"), ("twice.txt", "6"), ("Docs/x.txt", "7"), ("docs/X.txt", "8"));
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Update)) zip.Entries[1].ExternalAttributes = (int)FileAttributes.Hidden;
        temp.File(@"x\readme.txt", "old");
        Run.Ok(new ExtractOperation(archive, null, "", temp["x"]) { Prompts = new FakePrompts(), OverwriteAll = true, DeleteArchive = true });
        Assert.False(File.Exists(archive));
        string[] files = Directory.GetFiles(temp["x"], "*", SearchOption.AllDirectories);
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7", "8"], files.Select(File.ReadAllText).Order());
        Assert.Equal("2", File.ReadAllText(files.Single(f => File.GetAttributes(f).HasFlag(FileAttributes.Hidden))));

        // Packing a changed file into a tar file adds it once more, and the later version counts.
        using (var tar = new TarWriter(File.Create(temp["b.tar"])))
            foreach (string text in new[] { "old", "new" }) tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "a.txt") { DataStream = new MemoryStream(Encoding.ASCII.GetBytes(text)) });
        Run.Ok(new ExtractOperation(temp["b.tar"], null, "", temp["y"]) { Prompts = new FakePrompts(), OverwriteAll = true });
        Assert.Equal(["new"], Directory.GetFiles(temp["y"]).Select(File.ReadAllText));

        // A link that is the same name as its file needs no copy.
        using (var tar = new TarWriter(File.Create(temp["c.tar"])))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "readme") { DataStream = new MemoryStream("text"u8.ToArray()) });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "README") { LinkName = "readme" });
        }
        Run.Ok(new ExtractOperation(temp["c.tar"], null, "", temp["z"]) { Prompts = new FakePrompts() });
        Assert.Equal(["readme"], Directory.GetFiles(temp["z"]).Select(Path.GetFileName));
    }

    /// <summary>The second of two such files gets a number, which must be the same one each time.</summary>
    [Fact]
    public void Extracting_again_replaces_files_whose_names_are_one_on_windows()
    {
        using var temp = new TempDirectory();
        string[] Files() => [.. Directory.GetFiles(temp["x"]).Select(f => $"{Path.GetFileName(f)}: {File.ReadAllText(f)}").Order(StringComparer.OrdinalIgnoreCase)];
        FakePrompts Extract(string archive, ConflictChoice answer, bool overwriteAll = false)
        {
            var prompts = new FakePrompts { ConflictAnswer = answer };
            Run.Ok(new ExtractOperation(archive, null, "", temp["x"]) { Prompts = prompts, OverwriteAll = overwriteAll });
            return prompts;
        }
        string old = Zip(temp["old.zip"], ("README.txt", "1"), ("readme.txt", "2"), ("ReadMe.txt", "3")), later = Zip(temp["later.zip"], ("README.txt", "4"), ("readme.txt", "5"), ("ReadMe.txt", "6"));
        Assert.Equal(0, Extract(old, ConflictChoice.Cancel).Conflicts);
        string[] first = ["readme (2).txt: 2", "ReadMe (3).txt: 3", "README.txt: 1"], second = ["readme (2).txt: 5", "ReadMe (3).txt: 6", "README.txt: 4"];
        Assert.Equal(first, Files(), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 2; i++) Extract(later, ConflictChoice.Cancel, overwriteAll: true);
        Assert.Equal(second, Files(), StringComparer.OrdinalIgnoreCase);

        // Without that choice, each of the three is asked about.
        Assert.Equal(3, Extract(old, ConflictChoice.Skip).Conflicts);
        Assert.Equal(second, Files(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(3, Extract(old, ConflictChoice.Overwrite).Conflicts);
        Assert.Equal(first, Files(), StringComparer.OrdinalIgnoreCase);

        // A tar file can hold several versions of both. The last ones count.
        using (var tar = new TarWriter(File.Create(temp["versions.tar"])))
            foreach (string text in new[] { "old", "new" })
                foreach (string name in new[] { "README", "readme" })
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.ASCII.GetBytes($"{text} {name}")) });
        Directory.Delete(temp["x"], recursive: true);
        for (int i = 0; i < 2; i++) Extract(temp["versions.tar"], ConflictChoice.Cancel, overwriteAll: true);
        Assert.Equal(["new README", "new readme"], Directory.GetFiles(temp["x"]).Select(File.ReadAllText).Order(StringComparer.Ordinal));
    }

    /// <summary>The archive does not hold the numbered name, so a file that has it by chance is not one that "overwrite all" was meant for.</summary>
    [Fact]
    public void Extracting_asks_before_it_replaces_a_file_that_the_archive_does_not_hold()
    {
        using var temp = new TempDirectory();
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Skip };
        string archive = Zip(temp["a.zip"], ("README.txt", "1"), ("readme.txt", "2"), ("a:b", "3"), ("a?b", "4")), mine = temp.File(@"x\readme (2).txt", "mine"), other = temp.File(@"x\a_b (2)", "mine as well");
        temp.File(@"x\README.txt", "old");
        void Extract(bool delete = false) => Run.Ok(new ExtractOperation(archive, null, "", temp["x"]) { Prompts = prompts, OverwriteAll = true, DeleteArchive = delete });
        string[] Texts() => [.. new[] { temp[@"x\README.txt"], mine, temp[@"x\a_b"], other }.Select(File.ReadAllText)];

        Extract(delete: true);
        Assert.Equal((2, true), (prompts.Conflicts, File.Exists(archive))); // it still holds what was left out
        Assert.Equal(["1", "mine", "3", "mine as well"], Texts());

        prompts.ConflictAnswer = ConflictChoice.RenameAll;
        Extract();
        Assert.Equal((3, "2", "4"), (prompts.Conflicts, File.ReadAllText(temp[@"x\readme (2) (2).txt"]), File.ReadAllText(temp[@"x\a_b (2) (2)"])));

        prompts.ConflictAnswer = ConflictChoice.OverwriteAll;
        Extract();
        Assert.Equal(4, prompts.Conflicts);
        Assert.Equal(["1", "2", "3", "4"], Texts());
        // Now they are those of the archive.
        Extract(delete: true);
        Assert.Equal((4, false), (prompts.Conflicts, File.Exists(archive)));
    }

    [Fact]
    public void Directories_in_an_archive_have_sizes()
    {
        using var temp = new TempDirectory();
        // Some directories have entries of their own, others not, and "src" is also the beginning of another name.
        string archive = Zip(temp["a.zip"], ("src/", ""), ("src/one.txt", "1"), ("src/deep/er/two.txt", "22"), ("src/empty/", ""), ("Src/three.txt", "333"), ("srcs/four.txt", "4444"),
            ("twice/x.txt", "55555"), ("twice/x.txt", "666666"), ("top.txt", "7777777"));
        var sizes = ListingService.MeasureInside(archive, ["src", @"src\deep", @"src\empty", "Src", "srcs", "twice", "missing"], default);
        Assert.Equal((3, 2, 3), sizes["src"]);
        Assert.Equal((2, 1, 1), sizes[@"src\deep"]);
        Assert.Equal((0, 0, 0), sizes[@"src\empty"]);
        Assert.Equal((3, 1, 0), sizes["Src"]);
        Assert.Equal((4, 1, 0), sizes["srcs"]);
        Assert.Equal((6, 1, 0), sizes["twice"]); // the list shows only one of them as well
        Assert.Equal((0, 0, 0), sizes["missing"]);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ListingService.MeasureInside(archive, ["src"], cancel.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Upper_and_lower_case_make_two_files_in_an_archive(bool large)
    {
        using var temp = new TempDirectory();
        string archive = Zip(temp["linux.zip"], ("src/Makefile", "1"), ("src/makefile", "2"), ("src/other", "3"), ("BUILD", "4"), ("build/x.txt", "5"));
        string[] Names(string path) => [.. ListingService.List(path).Items.Where(i => !i.IsParent).Select(i => i.Name).Order(StringComparer.Ordinal)];
        long limit = large ? 0 : long.MaxValue;
        Assert.Equal(["BUILD", "build", "src"], Names(archive));
        Assert.Equal(["Makefile", "makefile", "other"], Names(archive + @"\src"));
        // A typed path leads to the directory as it is written in the archive.
        Listing typed = ListingService.List(archive + @"\SRC");
        Assert.Equal((@"src", @"src\other"), (typed.InnerPath, typed.Items.Single(i => i.Name == "other").InnerPath));
        Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(archive + @"\sr"));

        var operation = Run.Ok(new ExtractOperation(archive, [@"src\makefile"], "src", temp["x"]) { Prompts = new FakePrompts() });
        Assert.Equal((temp[@"x\makefile"], null), (operation.FileOf(@"src\makefile"), operation.FileOf(@"src\Makefile")));
        Assert.Equal(["2"], Directory.GetFiles(temp["x"]).Select(File.ReadAllText));

        Run.Ok(new ZipDeleteOperation(archive, [@"src\makefile", "BUILD"]) { Prompts = new FakePrompts(), LargeZip = limit });
        Assert.Equal([@"build\x.txt", @"src\Makefile", @"src\other"], ArchiveCatalog.Get(archive).Select(e => e.Path).Order(StringComparer.Ordinal));

        // The same for files that go into a typed directory, also below one that is new.
        Run.Ok(new PackOperation([temp.File("other", "newer"), temp.File("more", "6")], archive, "zip", CompressionLevel.Fastest, "SRC") { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll, LargeZip = limit });
        Run.Ok(new PackOperation([temp["more"]], archive, "zip", CompressionLevel.Fastest, @"SRC\New") { Prompts = new FakePrompts(), LargeZip = limit });
        Assert.Equal([(@"build\x.txt", "5"), (@"src\Makefile", "1"), (@"src\New\more", "6"), (@"src\more", "6"), (@"src\other", "newer")],
            Contents(temp, archive).Select(p => (p.Key, p.Value)).OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void Entries_are_taken_out_of_a_large_zip_file_directly()
    {
        using var temp = new TempDirectory();
        string archive = temp["a.zip"];
        string[] names = ["0.txt", "docs/", "docs/1.txt", "docs/2.txt", "3.txt", "4.txt"];
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            zip.Comment = "of the archive";
            foreach (string name in names)
            {
                ZipArchiveEntry entry = zip.CreateEntry(name);
                entry.Comment = "of " + name;
                if (name.EndsWith('/')) continue;
                using var writer = new StreamWriter(entry.Open());
                writer.Write(name + string.Concat(Enumerable.Range(0, 5000)));
            }
        }
        // The first one, a directory in the middle, the last one.
        foreach (string gone in new[] { "0.txt", "docs", "4.txt" })
        {
            long before = new FileInfo(archive).Length;
            ZipDeleteOperation operation = Run.Ok(new ZipDeleteOperation(archive, [gone]) { Prompts = new FakePrompts(), LargeZip = 0 });
            Assert.Equal((operation.FilesTotal, operation.BytesTotal), (operation.FilesDone, operation.BytesDone));
            Assert.InRange(new FileInfo(archive).Length, 0, before - 100);
            names = [.. names.Where(n => n != gone && !n.StartsWith(gone + "/"))];
            using ZipArchive zip = ZipFile.OpenRead(archive);
            Assert.Equal("of the archive", zip.Comment);
            Assert.Equal(names.Select(n => (n, "of " + n)), zip.Entries.Select(e => (e.FullName, e.Comment)));
            foreach (ZipArchiveEntry entry in zip.Entries.Where(e => !e.FullName.EndsWith('/')))
                using (var reader = new StreamReader(entry.Open())) Assert.Equal(entry.FullName + string.Concat(Enumerable.Range(0, 5000)), reader.ReadToEnd());
        }
        Run.Ok(new ZipDeleteOperation(archive, ["3.txt"]) { Prompts = new FakePrompts(), LargeZip = 0 });
        using (ZipArchive zip = ZipFile.OpenRead(archive)) Assert.Empty(zip.Entries);
        var missing = new ZipDeleteOperation(archive, ["3.txt"]) { Prompts = new FakePrompts(), LargeZip = 0 };
        missing.Run();
        Assert.Equal(OperationState.Failed, missing.State);
    }

    /// <summary>Repairs the archive when it is asked about an error, or leaves the file out.</summary>
    private sealed class Repairer(Action? repair) : IOperationPrompts
    {
        public List<string> Errors { get; } = [];
        public ErrorChoice OnError(FileOperation operation, string message, string path)
        {
            Errors.Add(message);
            repair?.Invoke();
            return repair is null ? ErrorChoice.Skip : ErrorChoice.Retry;
        }
        public (ConflictChoice, string?) OnConflict(FileOperation operation, Conflict conflict) => (ConflictChoice.Cancel, null);
        public ProtectedChoice OnWriteProtected(FileOperation operation, string path) => ProtectedChoice.Cancel;
        public bool MayChangeProtected(FileOperation operation, string archive) => false;
        public string? AskPassword(FileOperation operation, string archive) => null;
    }

    /// <summary>A wrong checksum lets the library read on, broken packed data does not.</summary>
    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)]
    public void One_damaged_file_does_not_keep_the_others_in_the_archive(CompressionLevel level)
    {
        using var temp = new TempDirectory();
        string archive = temp["a.zip"];
        string Text(string name) => name + string.Join(' ', Enumerable.Range(0, 5000).Select(i => i * 7919 % 10007));
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            foreach (string name in new[] { "a.txt", "b.txt", "c.txt" })
                using (var writer = new StreamWriter(zip.CreateEntry(name, level).Open())) writer.Write(Text(name));
        byte[] good = File.ReadAllBytes(archive), bad = [.. good];
        bad.AsSpan(good.Length / 2, 200).Fill(0xFF);
        File.WriteAllBytes(archive, bad);

        var skip = new Repairer(null);
        ExtractOperation operation = Run.Ok(new ExtractOperation(archive, null, "", temp["x"]) { Prompts = skip });
        Assert.EndsWith("b.txt", Assert.Single(skip.Errors));
        Assert.Equal((1, 3, 3), (operation.Skipped, operation.FilesDone, operation.FilesTotal));
        Assert.Equal(["a.txt", "c.txt"], Directory.GetFiles(temp["x"]).Select(Path.GetFileName));
        Assert.Equal(Text("c.txt"), File.ReadAllText(temp[@"x\c.txt"]));

        ExtractOperation check = Run.Ok(new ExtractOperation(archive, null, "", null) { Prompts = new Repairer(null) });
        Assert.Equal((1, 3), (check.Skipped, check.FilesDone));

        var retry = new Repairer(() => File.WriteAllBytes(archive, good));
        operation = Run.Ok(new ExtractOperation(archive, null, "", temp["y"]) { Prompts = retry });
        Assert.Single(retry.Errors);
        Assert.Equal((0, operation.BytesTotal), (operation.Skipped, operation.BytesDone));
        Assert.Equal([Text("a.txt"), Text("b.txt"), Text("c.txt")], Directory.GetFiles(temp["y"]).Select(File.ReadAllText));
    }

    [Fact]
    public void What_lies_behind_the_damage_in_a_tar_gz_file_is_reported_as_lost()
    {
        using var temp = new TempDirectory();
        var random = new Random(1);
        foreach (string name in new[] { "1.bin", "2.bin", "3.bin" })
        {
            byte[] data = new byte[300_000];
            random.NextBytes(data);
            File.WriteAllBytes(temp[name], data);
        }
        Run.Ok(new PackOperation([temp["1.bin"], temp["2.bin"], temp["3.bin"]], temp["a.tar.gz"], "tar.gz", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        File.WriteAllBytes(temp["a.tar.gz"], File.ReadAllBytes(temp["a.tar.gz"])[..450_000]);
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        var operation = new ExtractOperation(temp["a.tar.gz"], ["1.bin", "2.bin", "3.bin"], "", temp["x"]) { Prompts = prompts };
        operation.Run();
        Assert.Equal(OperationState.Failed, operation.State);
        Assert.Equal(["1.bin"], Directory.Exists(temp["x"]) ? Directory.GetFiles(temp["x"]).Select(Path.GetFileName) : ["1.bin"]);
    }

    [Fact]
    public async Task Changing_a_large_zip_file_can_be_cancelled_while_it_is_copied()
    {
        using var temp = new TempDirectory();
        string archive = temp["big.zip"];
        const long size = 3L << 30;
        using (FileStream stream = File.Create(archive)) stream.SetLength(size); // what is in it does not matter before the copy is complete
        var manager = new OperationManager();
        var operation = new ZipDeleteOperation(archive, ["a.txt"]) { Prompts = new FakePrompts() };
        Task done = manager.Start(operation);
        while (operation.BytesDone == 0 && operation.IsActive) await Task.Delay(1);
        Assert.Equal((size, true), (operation.BytesTotal, operation.Fraction < 1));
        operation.Cancel();
        await done;
        Assert.Equal(OperationState.Cancelled, operation.State);
        Assert.Equal(["big.zip"], Directory.GetFiles(temp.Path).Select(Path.GetFileName));
    }

    [Fact]
    public void A_file_in_the_place_of_a_directory_is_asked_about()
    {
        using var temp = new TempDirectory();
        temp.File(@"src\docs\a.txt", "a");
        temp.File(@"src\z.txt", "z");
        Run.Ok(new PackOperation([temp[@"src\docs"], temp[@"src\z.txt"]], temp["a.zip"], "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        string blocking = temp.File(@"x\docs", "a file");
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        ExtractOperation operation = Run.Ok(new ExtractOperation(temp["a.zip"], null, "", temp["x"]) { Prompts = prompts });
        Assert.Equal((2, 2), (operation.Skipped, prompts.Errors.Count)); // the directory and the file in it
        Assert.Equal(("a file", "z"), (File.ReadAllText(blocking), File.ReadAllText(temp[@"x\z.txt"])));
    }
}
