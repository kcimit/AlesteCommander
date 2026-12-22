using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Search;
using AlesteCommander.Dialogs;
using AlesteCommander.Panels;

namespace AlesteCommander.Tests;

public sealed class ChecksumTests
{
    private const string Digits = "123456789", Crc = "cbf43926", Md5 = "25f9e794323b453885f5181f1b624d0b", Sha1 = "f7c3bc1d808e04732adf679965ccc34ca7ae3441",
        Sha256 = "15e2b0d3c33891ebb0f1ef609ec419420c20e320ce94c65fbc8c3312448eb225";

    private static ChecksumOperation Make(string? list, ChecksumKind kind, FakePrompts prompts, params string[] paths) => Run.Ok(new ChecksumOperation(paths, list, kind) { Prompts = prompts });

    private static List<ChecksumResult> Check(string list) => Run.Ok(new ChecksumCheckOperation(Checksums.Read(list).Entries) { Prompts = new FakePrompts() }).Results;

    private static ChecksumList Parse(string text, string path) => Checksums.Parse(text.Split('\n'), path);

    private static string States(IEnumerable<ChecksumResult> results) => string.Join(' ', results.Select(r => $"{r.Entry.Name}={r.State}"));

    [Fact]
    public void Checksums_are_those_of_other_programs()
    {
        using var temp = new TempDirectory();
        string file = temp.File("a", Digits), empty = temp.File("b", ""), large = temp["c"];
        Assert.Equal((Crc, Md5, Sha1, Sha256), (Checksums.Of(file, ChecksumKind.Crc32), Checksums.Of(file, ChecksumKind.Md5), Checksums.Of(file, ChecksumKind.Sha1), Checksums.Of(file, ChecksumKind.Sha256)));
        Assert.Equal(("00000000", "d41d8cd98f00b204e9800998ecf8427e"), (Checksums.Of(empty, ChecksumKind.Crc32), Checksums.Of(empty, ChecksumKind.Md5)));
        Assert.Equal([128, 96], new[] { ChecksumKind.Sha512, ChecksumKind.Sha384 }.Select(k => Checksums.Of(file, k).Length));

        // More than one buffer, and an end that is no multiple of eight bytes. Known value: zlib.crc32(bytes(i % 251 for i in range(2500003))).
        File.WriteAllBytes(large, Enumerable.Range(0, 2_500_003).Select(i => (byte)(i % 251)).ToArray());
        var steps = new List<long>();
        Assert.Equal("b73bf4fc", Checksums.Of(large, ChecksumKind.Crc32, steps.Add));
        Assert.Equal([1 << 20, 2 << 20, 2_500_003], steps);
    }

    [Theory]
    [InlineData("disk.iso.sha256", true)]
    [InlineData("photos.SFV", true)]
    [InlineData("SHA256SUMS", true)]
    [InlineData("md5sum.txt", true)]
    [InlineData("Fedora-43-CHECKSUM", true)]
    [InlineData("x.sha", true)]
    [InlineData("SHA256SUMS.gpg", false)]
    [InlineData("sha256 explained.txt", false)]
    [InlineData("command5", false)]
    [InlineData("notes.txt", false)]
    public void Lists_are_known_by_their_names(string name, bool expected) => Assert.Equal(expected, Checksums.IsList(name));

    [Theory]
    [InlineData("SHA256SUMS", Sha256 + " *docs/a b.txt", @"docs\a b.txt")] // sha256sum in Windows
    [InlineData("SHA256SUMS", Sha256 + "  a.txt", "a.txt")] // sha256sum in Linux
    [InlineData("SHA256SUMS", Sha256 + "   a.txt", " a.txt")] // the name begins with a space
    [InlineData("x.md5", Md5 + "\ta.txt", "a.txt")]
    [InlineData("x.sha1", Sha1 + " a.txt", "a.txt")]
    [InlineData("CHECKSUM", "SHA256 (a (1).iso) = " + Sha256, "a (1).iso")] // BSD, Fedora
    [InlineData("x.sfv", "docs\\a b.txt  CBF43926", @"docs\a b.txt")]
    [InlineData("x.sfv", "deadbeef file " + Crc, "deadbeef file")]
    [InlineData("disk.iso.sha256", Sha256, "disk.iso")] // only the checksum
    [InlineData("disk.iso.md5.txt", Md5 + "  ", "disk.iso")]
    public void Lists_of_other_programs_are_read(string file, string line, string name)
    {
        ChecksumList list = Parse("# comment\r\n; comment\r\n\r\n" + line + "\r\n", @"C:\dir\" + file);
        ChecksumEntry entry = Assert.Single(list.Entries);
        Assert.Equal((@"C:\dir\" + name, 0, false), (entry.Path, list.NotUnderstood, entry.IsElsewhere));
        Assert.Contains(entry.Hash, new[] { Crc, Md5, Sha1, Sha256 });
    }

    /// <summary>A list can come from anywhere. Reading it must not connect to a computer, where Windows would sign in by itself.</summary>
    [Fact]
    public void Files_on_other_computers_are_only_read_on_request()
    {
        ChecksumList list = Parse($"{Md5} *//evil/share/a\n{Md5} *\\\\?\\C:\\b\n{Md5} *../c\n{Md5} */d\nnot a checksum\nabc\n", @"C:\dir\x.md5");
        Assert.Equal(2, list.NotUnderstood);
        Assert.Equal([(@"\\evil\share\a", true), (@"\\?\C:\b", true), (@"C:\c", false), (@"C:\d", false)], list.Entries.Select(e => (e.Path, e.IsElsewhere)));
        // Windows takes these for the same.
        Assert.All(Parse($"{Md5} *\\??\\UNC\\evil\\share\\a\n{Md5} */??/UNC/evil/share/a\n", @"C:\dir\x.md5").Entries, e => Assert.Equal((@"\\?\UNC\evil\share\a", true), (e.Path, e.IsElsewhere)));
        Assert.False(Parse($"{Md5} *a", @"\\nas\share\x.md5").Entries[0].IsElsewhere);
        Assert.False(Parse($"{Md5} *\\\\NAS\\share\\b\\a", @"\\nas\share\x.md5").Entries[0].IsElsewhere);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        ChecksumEntry silent = Parse($"{Md5} *\\\\192.0.2.1\\share\\a", @"C:\dir\x.md5").Entries[0]; // nobody answers there
        Assert.Equal(ChecksumState.NotChecked, Run.Ok(new ChecksumCheckOperation([silent]) { Prompts = new FakePrompts() }).Results[0].State);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"{watch.ElapsedMilliseconds} ms");
    }

    [Theory]
    [InlineData("SHA256: " + Sha256 + " (disk.iso)", ChecksumKind.Sha256)]
    [InlineData("  " + Md5 + "\r\n", ChecksumKind.Md5)]
    [InlineData("sha1 " + Sha1 + " of 20261222", ChecksumKind.Sha1)]
    [InlineData("20261222", null)]
    [InlineData("x" + Md5, null)]
    [InlineData("no checksum", null)]
    [InlineData("SHA-1: " + Sha1 + "\r\nSHA-256: " + Sha256 + "\r\n", ChecksumKind.Sha256)] // the better one of the same file
    public void A_copied_checksum_is_found_among_other_words(string text, ChecksumKind? kind)
    {
        Assert.Equal(kind, Checksums.Find(text, @"C:\a", anyLength: false)?.Kind);
        if (text == "20261222") Assert.Equal(ChecksumKind.Crc32, Checksums.Find(text, @"C:\a", anyLength: true)?.Kind);
    }

    /// <summary>With the checksum of another file, a good one would look damaged.</summary>
    [Fact]
    public void In_a_copied_list_the_line_of_the_file_counts()
    {
        string[] sums = [.. "abcde".Select(c => new string(c, 64))];
        string list = $"{sums[0]}  my b.iso\n{sums[1]} *dir/a.iso\n{sums[2]}  B.iso\n{sums[3]}  b.iso.sig\n", page = $"b.iso.sig: {sums[0]}\nxb.iso {sums[1]} 5 MB\nb.iso (5 MB): {sums[2]}\n";
        foreach (string text in new[] { list, page, list.Replace("\n", "\r\n") }) Assert.Equal(sums[2], Checksums.Find(text, @"C:\b.iso", anyLength: false)?.Hash);
        Assert.Equal(sums[1], Checksums.Find(list, @"C:\a.iso", anyLength: false)?.Hash);
        Assert.Null(Checksums.Find(list, @"C:\c.iso", anyLength: true));
        Assert.Equal(sums[4], Checksums.Find($"{sums[4]}\n{sums[4].ToUpperInvariant()}  other.iso", @"C:\c.iso", anyLength: true)?.Hash);
    }

    /// <summary>Where the name comes first, it can look like a comment.</summary>
    [Theory]
    [InlineData(ChecksumKind.Crc32)]
    [InlineData(ChecksumKind.Md5)]
    public void Files_whose_names_look_like_comments_are_checked(ChecksumKind kind)
    {
        using var temp = new TempDirectory();
        string[] names = ["#1 Hits.mp3", ";b.mp3", "c.mp3"];
        foreach (string name in names) temp.File(name, Digits);
        string list = temp["x" + Checksums.Extension(kind)];
        Make(list, kind, new FakePrompts(), [.. names.Select(n => temp[n])]);
        File.WriteAllText(temp["#1 Hits.mp3"], "damaged");
        Assert.Equal([ChecksumState.Different, ChecksumState.Same, ChecksumState.Same], Check(list).Select(r => r.State));

        // As other programs write it.
        ChecksumList other = Parse($"; made by hand\n# no checksum here\n#1 Hits.mp3 {Crc}\n", @"C:\x.sfv");
        Assert.Equal((@"C:\#1 Hits.mp3", 0), (Assert.Single(other.Entries).Path, other.NotUnderstood));
    }

    [Fact]
    public void Large_lists_are_read_and_endless_lines_left_out()
    {
        using var temp = new TempDirectory();
        const int count = 66_000;
        string sum = new('a', 128), directory = string.Join('/', Enumerable.Repeat(new string('d', 200), 5));
        using (var writer = new StreamWriter(temp["x.sha512"]))
        {
            for (int i = 0; i < count; i++) writer.Write(Checksums.Line($"{directory}/{i}", sum, ChecksumKind.Sha512));
            writer.Write(new string('x', 1 << 20) + "\n" + sum + " *ä");
        }
        Assert.True(new FileInfo(temp["x.sha512"]).Length > 64 << 20);
        ChecksumList list = Checksums.Read(temp["x.sha512"]);
        Assert.Equal((count + 1, 1, "ä"), (list.Entries.Count, list.NotUnderstood, list.Entries[^1].Name));
        Assert.All(list.Entries.Take(count).Index(), e => Assert.EndsWith($"d/{e.Index}", e.Item.Name));

        // One that could not be read again is not made.
        string file = temp.File("a.txt", Digits);
        var operation = new ChecksumOperation([file], temp["y.md5"], ChecksumKind.Md5) { Prompts = new FakePrompts(), LargestList = 40 };
        operation.Run();
        Assert.Equal((OperationState.Failed, false), (operation.State, File.Exists(temp["y.md5"])));
        Assert.Contains("too many files", operation.Error!.Message);
        operation = new ChecksumOperation([file, temp.File("b.txt")], temp["y.md5"], ChecksumKind.Md5) { Prompts = new FakePrompts(), MostEntries = 1 };
        operation.Run();
        Assert.Equal((OperationState.Failed, false), (operation.State, File.Exists(temp["y.md5"])));
        foreach (var kind in Checksums.All)
            foreach (string name in new[] { "#ä", @"b\c" }) Assert.InRange(Checksums.LineLength(name, kind) - Encoding.UTF8.GetByteCount(Checksums.Line(name, Checksums.Of(file, kind), kind)), 0, 3);
    }

    /// <summary>Short lines take little space on the drive and much memory.</summary>
    [Fact]
    public void A_list_with_too_many_files_is_refused()
    {
        string[] lines = ["; comment", $"a {Crc}", "nonsense", $"b {Crc}"];
        Assert.Equal(2, Checksums.Parse(lines, @"C:\x.sfv", most: 2).Entries.Count);
        Assert.Contains("\"x.sfv\" names too many files", Assert.Throws<IOException>(() => Checksums.Parse([.. lines, $"c {Crc}"], @"C:\x.sfv", most: 2)).Message);

        // Several that are read together have no more than a single one.
        using var temp = new TempDirectory();
        string[] lists = [temp.File("1.sfv", $"a {Crc}\nb {Crc}"), temp.File("2.sfv", "; nothing"), temp.File("3.sfv", $"c {Crc}")];
        Assert.Equal([2, 0, 1], Checksums.ReadAll(lists, most: 3).Select(l => l.Entries.Count));
        Assert.Contains("\"3.sfv\" and the lists before it name too many files: more than 2.", Assert.Throws<IOException>(() => Checksums.ReadAll(lists, most: 2)).Message);
        Assert.Contains("too many files", Run.Ok(new ChecksumSearchOperation([NativeFind.Get(temp.Path)!], named: 2) { Prompts = new FakePrompts(), MostEntries = 3 }).Others[0].Details);
    }

    [Theory]
    [InlineData("photos december", "photos december.sha256")]
    [InlineData("notes.txt", "notes.txt.sha256")]
    [InlineData("a.sfv", "a.sfv")]
    [InlineData("SHA256SUMS", "SHA256SUMS")]
    public void A_list_gets_a_name_by_which_it_is_known(string typed, string expected)
    {
        Assert.Equal(@"C:\md5sums\" + expected, Checksums.WithExtension(@"C:\md5sums\" + typed, ChecksumKind.Sha256));
        Assert.True(Checksums.IsList(expected));
    }

    [Fact]
    public void Files_without_a_checksum_are_known()
    {
        static FileItem Item(string path, bool directory = false) => new() { Name = PathUtil.FileName(path), FullPath = path, Attributes = directory ? FileAttributes.Directory : FileAttributes.Normal };
        var entries = Parse($"{Md5} *A.txt\n{Md5} *sub/deep/b.txt\n", @"C:\dir\x.md5").Entries;
        FileItem[] items = [Item(@"C:\dir\a.txt"), Item(@"C:\dir\b.txt"), Item(@"C:\dir\sub", true), Item(@"C:\dir\su", true)];
        Assert.Equal(["b.txt", "su"], Checksums.WithoutChecksum(items, entries).Select(i => i.Name));
    }

    /// <summary>Each of these names is asked for before Windows signs in there.</summary>
    [Fact]
    public void The_question_before_connecting_names_all_computers()
    {
        string[] places = [.. Enumerable.Range(1, 250).Select(i => $@"\\pc{i}\share")];
        string few = UiPrompts.QuestionToConnect(places[..9]), many = UiPrompts.QuestionToConnect(places);
        Assert.All(places[..9], p => Assert.Contains(p, few));
        Assert.StartsWith("Some of the files are in 9 places on other computers.", few);
        Assert.DoesNotContain("more", few);
        Assert.StartsWith("Some of the files are in 250 places on other computers.", many);
        Assert.EndsWith("… and 50 more", many);
        Assert.StartsWith("Some of the files are on another computer.", UiPrompts.QuestionToConnect(places[..1]));
    }

    [Theory]
    [InlineData(ChecksumKind.Sha256)]
    [InlineData(ChecksumKind.Crc32)]
    public void A_directory_is_saved_and_checked(ChecksumKind kind)
    {
        using var temp = new TempDirectory();
        temp.File(@"set\a.txt", "a");
        string changed = temp.File(@"set\sub\Фото 1.jpg", "b"), gone = temp.File(@"set\sub\z.txt", "z");
        temp.File(@"set\report.", "x"); // Windows itself drops the dot
        string dot = temp[@"set\report."];
        File.WriteAllText(PathUtil.Extended(dot), "dot");
        string list = temp["set" + Checksums.Extension(kind)];
        ChecksumOperation operation = Make(list, kind, new FakePrompts(), temp["set"]);
        Assert.Equal(operation.FilesTotal, operation.Saved);
        Assert.Contains(temp.Path, operation.TouchedDirectories);
        Assert.False(File.Exists(list + ".~tmp"));

        string text = File.ReadAllText(list);
        Assert.Equal(kind == ChecksumKind.Crc32, text.Contains(@"set\sub\Фото 1.jpg ") && text.Contains('\r'));
        Assert.Equal(kind == ChecksumKind.Sha256, text.Contains(" *set/sub/Фото 1.jpg\n") && !text.Contains('\r'));
        Assert.All(Check(list), r => Assert.Equal(ChecksumState.Same, r.State));

        File.WriteAllText(changed, "c");
        File.Delete(gone);
        using (File.Open(temp[@"set\a.txt"], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            List<ChecksumResult> results = Check(list);
            Assert.Equal([(ChecksumState.Different, "Фото 1.jpg"), (ChecksumState.Missing, "z.txt"), (ChecksumState.Unreadable, "a.txt")],
                results.Where(r => r.State != ChecksumState.Same).Select(r => (r.State, PathUtil.FileName(r.Entry.Path))).OrderBy(r => r.State));
            Assert.Contains(" instead of ", results.Single(r => r.State == ChecksumState.Different).Details);
        }

        // A list in the directory itself does not contain itself, also when it is made again.
        string inside = temp[@"set\all" + Checksums.Extension(kind)];
        Make(inside, kind, new FakePrompts(), temp["set"]);
        Make(inside, kind, new FakePrompts(), temp["set"]);
        Assert.DoesNotContain(PathUtil.FileName(inside), File.ReadAllText(inside));
        File.Delete(PathUtil.Extended(dot));
    }

    [Fact]
    public void Lists_in_the_code_page_of_windows_are_read()
    {
        using var temp = new TempDirectory();
        string name = TextEncoding.Ansi.GetString([0x61, 0xE4]) + ".txt"; // some letter behind the "a", which one depends on Windows
        temp.File(name, Digits);
        File.WriteAllBytes(temp["x.md5"], TextEncoding.Ansi.GetBytes($"{Md5} *{name}\r\n"));
        Assert.Equal(name + "=Same", States(Check(temp["x.md5"])));
        File.WriteAllText(temp["y.md5"], $"{Md5} *{name}\r\n", Encoding.Unicode);
        Assert.Equal(name + "=Same", States(Check(temp["y.md5"])));
    }

    /// <summary>A file that was damaged since then would get a checksum that fits the damage.</summary>
    [Fact]
    public void An_old_checksum_next_to_a_file_is_not_replaced_without_a_question()
    {
        using var temp = new TempDirectory();
        string a = temp.File("a.txt", Digits), b = temp.File(@"dir\b.txt", Digits), old = temp.File("a.txt.md5", "old");
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Skip };
        Assert.Equal(1, Make(null, ChecksumKind.Md5, prompts, a, temp["dir"], old).Saved);
        Assert.Equal((1, "old", $"{Md5} *b.txt\n"), (prompts.Conflicts, File.ReadAllText(old), File.ReadAllText(b + ".md5")));

        prompts.ConflictAnswer = ConflictChoice.OverwriteAll;
        Assert.Equal(2, Make(null, ChecksumKind.Md5, prompts, a, temp["dir"]).Saved);
        Assert.Equal((2, $"{Md5} *a.txt\n"), (prompts.Conflicts, File.ReadAllText(old)));
        Assert.Equal(4, Directory.GetFiles(temp.Path, "*", SearchOption.AllDirectories).Length); // no checksums of checksums
    }

    /// <summary>Reading all files can take an hour. The locked one shows that none was read: nobody was asked about it.</summary>
    [Fact]
    public void A_place_that_cannot_be_written_shows_before_the_files_are_read()
    {
        using var temp = new TempDirectory();
        string locked = temp.File("a.txt"), old = temp.File("old.md5", "old");
        File.SetAttributes(old, FileAttributes.ReadOnly);
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            foreach (string list in new[] { temp[@"missing\x.md5"], old, @"\\pc\share.md5" })
            {
                var prompts = new FakePrompts();
                var operation = new ChecksumOperation([locked], list, ChecksumKind.Md5) { Prompts = prompts };
                operation.Run();
                Assert.Equal((OperationState.Failed, 0), (operation.State, prompts.Errors.Count));
                Assert.Contains($"\"{list}\"", operation.Error!.Message);
            }
        Assert.Equal(["a.txt", "old.md5"], Directory.GetFiles(temp.Path).Select(Path.GetFileName).Order());
        Assert.Equal("old", File.ReadAllText(old));
    }

    /// <summary>NTFS allows half of an emoji, UTF-8 does not.</summary>
    [Fact]
    public void A_name_that_cannot_be_written_is_left_out_alone()
    {
        using var temp = new TempDirectory();
        string broken = temp.File("a\uD83D.txt", Digits), good = temp.File("b\uD83D\uDE00.txt", Digits);
        foreach (string? list in new[] { temp["x.md5"], null })
        {
            var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
            ChecksumOperation operation = Make(list, ChecksumKind.Md5, prompts, broken, good);
            Assert.Equal((1, 1, $"{Md5} *b\uD83D\uDE00.txt\n"), (operation.Skipped, operation.Saved, File.ReadAllText(list ?? good + ".md5")));
            Assert.Contains("half of a character", Assert.Single(prompts.Errors));
        }
    }

    /// <summary>Whoever reads "missing" believes that the file was deleted.</summary>
    [Fact]
    public void Files_without_access_are_not_missing()
    {
        using var temp = new TempDirectory();
        temp.File(@"closed\a.txt", Digits);
        char free = "QRSTUVWXYZ".First(c => !Directory.Exists(c + @":\"));
        string list = temp.File("x.md5", $"{Md5} *closed/a.txt\n{Md5} *gone.txt\n{Md5} *gone/b.txt\n{Md5} *{free}:/c.txt\n");
        var directory = new DirectoryInfo(temp["closed"]);
        DirectorySecurity before = directory.GetAccessControl(AccessControlSections.Access), closed = directory.GetAccessControl(AccessControlSections.Access);
        closed.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny));
        directory.SetAccessControl(closed);
        try
        {
            List<ChecksumResult> results = Check(list);
            Assert.Equal([ChecksumState.Unreadable, ChecksumState.Missing, ChecksumState.Missing, ChecksumState.Unreadable], results.Select(r => r.State));
            Assert.Equal($@"{free}:\ is not there", results[3].Details);
        }
        finally
        {
            closed.RemoveAccessRuleAll(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny));
            directory.SetAccessControl(closed);
        }
        Assert.Equal(ChecksumState.Same, Check(list)[0].State);
    }

    /// <summary>A computer that is switched off takes up to a minute for every question.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // it goes away during the check
    public void A_place_that_does_not_answer_is_asked_once(bool goesAway)
    {
        using var temp = new TempDirectory();
        string free = "QRSTUVWXYZ".First(c => !Directory.Exists(c + @":\")) + @":\", here = temp.File("here.txt", Digits);
        var entries = Parse(string.Join('\n', Enumerable.Range(1, 5).Select(i => $"{Md5} *{free}{i}.txt").Append($"{Md5} *here.txt").Append($"{Md5} *gone.txt")), temp["x.md5"]).Entries;
        int asked = 0, opened = 0, questions = 0;
        List<ChecksumResult> results = Run.Ok(new ChecksumCheckOperation(entries)
        {
            Prompts = new FakePrompts(),
            Patience = TimeSpan.Zero, Ask = root => root != free || (++questions == 1 && goesAway) ? null : $"{free} is not there",
            Get = path => !path.StartsWith(free) ? NativeFind.Get(path) : ++asked > 0 && goesAway ? new FileItem { Name = PathUtil.FileName(path), FullPath = path } : null,
            Calculate = (entry, progress) => { if (entry.Path.StartsWith(free)) opened++; return Checksums.Of(entry.Path, entry.Kind, progress); },
        }).Results;
        Assert.Equal(goesAway ? (5, 1, 2) : (0, 0, 1), (asked, opened, questions));
        Assert.All(results.Take(5), r => Assert.Equal((ChecksumState.Unreadable, $"{free} is not there"), (r.State, r.Details)));
        Assert.Equal([ChecksumState.Same, ChecksumState.Missing], results.Skip(5).Select(r => r.State));
    }

    /// <summary>A check of some hours must not be lost because the network was gone for a moment.</summary>
    [Fact]
    public void A_place_that_comes_back_is_read_again()
    {
        using var temp = new TempDirectory();
        string[] names = ["a", "b", "c", "d"];
        foreach (string name in names) temp.File(name, Digits);
        string list = temp.File("x.md5", string.Concat(names.Select(n => $"{Md5} *{n}\n")));
        var opened = new List<string>();
        int gone = 0, asked = 0;
        // Each time that b is read, the place goes away for some questions.
        ChecksumCheckOperation Check(int questions, Func<bool> isDamaged, int patience) => Run.Ok(new ChecksumCheckOperation(Checksums.Read(list).Entries)
        {
            Prompts = new FakePrompts(), Pause = TimeSpan.FromMilliseconds(1), Patience = TimeSpan.FromMilliseconds(patience),
            Ask = _ => { asked++; return gone-- > 0 ? "gone" : null; }, // once before the first file, and then after each error
            Calculate = (entry, progress) =>
            {
                opened.Add(entry.Name);
                if (entry.Name != "b" || !isDamaged()) return Checksums.Of(entry.Path, entry.Kind, progress);
                gone = questions;
                throw new IOException("failed");
            },
        });

        int failures = 0;
        Assert.Equal("a=Same b=Same c=Same d=Same", States(Check(3, () => failures++ == 0, 60_000).Results));
        Assert.Equal((5, "a b b c d"), (asked, string.Join(' ', opened)));

        // A damaged file that makes a USB drive go away each time is not tried for ever, and does not take the others with it.
        opened.Clear();
        ChecksumCheckOperation damaged = Check(1, () => true, 60_000);
        Assert.Equal(("a=Same b=Unreadable c=Same d=Same", "failed", "a b b c d"), (States(damaged.Results), damaged.Results[1].Details, string.Join(' ', opened)));

        // One that stays away is given up.
        opened.Clear();
        ChecksumCheckOperation lost = Check(int.MaxValue, () => true, 20);
        Assert.Equal(("a=Same b=Unreadable c=Unreadable d=Unreadable", "gone", "a b"), (States(lost.Results), lost.Results[3].Details, string.Join(' ', opened)));
    }

    /// <summary>With one list next to each of thousands of photos, nobody can wait for each of them.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // it comes back
    public void Lists_in_a_place_that_does_not_answer_are_not_all_tried(bool comesBack)
    {
        using var temp = new TempDirectory();
        for (int i = 1; i <= 5; i++) temp.File($@"photos\{i}.jpg.md5", $"{Md5} *{i}.jpg");
        int asked = 0;
        FileStream locked = File.Open(temp[@"photos\2.jpg.md5"], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using (locked)
        {
            ChecksumSearchOperation search = Run.Ok(new ChecksumSearchOperation([NativeFind.Get(temp["photos"])!])
            {
                Prompts = new FakePrompts(), Pause = TimeSpan.FromMilliseconds(1), Patience = comesBack ? TimeSpan.FromMinutes(1) : TimeSpan.Zero,
                Ask = _ => { if (++asked == 1) return null; if (asked == 2 || !comesBack) return "gone"; locked.Dispose(); return null; },
            });
            Assert.Equal(comesBack ? (5, 3) : (1, 2), (search.Lists.Count, asked));
            Assert.Equal(comesBack ? 0 : 4, search.Others.Count(r => r is { State: ChecksumState.Unreadable, Details: "gone" }));
        }
    }

    /// <summary>They are on a drive that is not connected, and not deleted. When the drive is there, they are deleted.</summary>
    [Fact]
    public void Files_behind_a_link_to_a_missing_drive_are_not_missing()
    {
        using var temp = new TempDirectory();
        string free = "QRSTUVWXYZ".First(c => !Directory.Exists(c + @":\")) + @":\";
        temp.File(@"there\a.txt", Digits);
        temp.Junction("good", temp["there"]);
        temp.Junction("deleted", temp.Dir("away"));
        string unplugged = temp.Junction("unplugged", temp.Dir("drive"));
        Directory.Delete(temp["away"]);
        string list = temp.File("x.md5", string.Concat(new[] { "good/a.txt", "good/gone.txt", "deleted/a.txt", "gone/a.txt", "unplugged/a.txt", "unplugged/sub/b.txt" }.Select(n => $"{Md5} *{n}\n")));
        List<ChecksumResult> results = Run.Ok(new ChecksumCheckOperation(Checksums.Read(list).Entries)
        {
            Prompts = new FakePrompts(), Target = link => link == unplugged ? free + "photos" : NativeFind.LinkTarget(link),
        }).Results;
        Assert.Equal([ChecksumState.Same, ChecksumState.Missing, ChecksumState.Missing, ChecksumState.Missing, ChecksumState.Unreadable, ChecksumState.Unreadable], results.Select(r => r.State));
        Assert.Equal($"the link \"{unplugged}\" leads to \"{free}photos\\a.txt\": {free} is not there", results[4].Details);

        // A link to a single file needs a privilege.
        try { File.CreateSymbolicLink(temp["link.txt"], temp[@"there\a.txt"]); } catch (IOException) { return; }
        string single = temp.File("y.md5", $"{Md5} *link.txt");
        Assert.Equal(ChecksumState.Same, Check(single).Single().State);
        File.Delete(temp[@"there\a.txt"]);
        Assert.Equal(ChecksumState.Missing, Check(single).Single().State);
    }

    /// <summary>Windows signs in by itself on every computer that a path leads to, and a link on a USB drive can lead anywhere.</summary>
    [Fact]
    public void Links_to_other_computers_are_known_before_they_are_opened()
    {
        var links = new Dictionary<string, (string? To, bool IsJunction)>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\usb\a.md5"] = (@"\\evil\share\a.md5", false), [@"C:\usb\dir"] = (@"\\evil\share", false), [@"C:\usb\twice"] = (@"..\usb\dir\sub", false),
            [@"C:\nas"] = (@"\\nas\photos\", false), [@"\\nas\photos\away"] = (@"\\evil\share", false), [@"\\nas\photos\theirs"] = (@"D:\other", true), [@"\\nas\photos\drive"] = (@"D:\other", false),
            [@"\\nas\photos\2024"] = (@"\\archive\photos\2024", false), [@"\\archive\photos\2024\away"] = (@"\\evil\share", false),
            [@"C:\usb\near"] = (@"C:\real", true), [@"C:\usb\mounted"] = (@"\\?\Volume{0}\x", true), [@"C:\1"] = (@"C:\2", true), [@"C:\2"] = (@"C:\1", true), [@"C:\usb\rooted"] = (@"\real\b", false),
            [@"C:\usb\kernel"] = (@"\\?\GLOBALROOT\Device\Mup\evil\share", false), [@"C:\usb\shadow"] = (@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1\photos", false), [@"C:\usb\secret"] = (null, false),
        };
        FileItem Get(string path)
        {
            Assert.False(path.StartsWith(@"\\evil", StringComparison.OrdinalIgnoreCase), path);
            uint tag = links.TryGetValue(path, out var link) ? link.IsJunction ? FileItem.TagMountPoint : FileItem.TagSymlink : 0;
            return new FileItem { Name = PathUtil.FileName(path), FullPath = path, Attributes = tag != 0 ? FileAttributes.ReparsePoint : FileAttributes.Normal, ReparseTag = tag };
        }
        (PathEnd, string, string?) Follow(string path, string directory)
        {
            Links from = Links.From(directory, Get, p => links[p].To, _ => null);
            PathTrace trace = from.Follow(path);
            Assert.Equal(trace.Place, from.Follow(path).Place); // the second time from its memory
            return (trace.End, trace.Place, trace.Link);
        }

        Assert.Equal((PathEnd.There, @"C:\usb\b.md5", null), Follow(@"C:\usb\b.md5", @"C:\usb"));
        Assert.Equal((PathEnd.Elsewhere, @"\\evil\share\a.md5", @"C:\usb\a.md5"), Follow(@"C:\usb\a.md5", @"C:\usb"));
        Assert.Equal((PathEnd.Elsewhere, @"\\evil\share\sub\b", @"C:\usb\dir"), Follow(@"C:\usb\dir\sub\b", @"C:\usb"));
        Assert.Equal((PathEnd.Elsewhere, @"\\evil\share\sub\b", @"C:\usb\twice"), Follow(@"C:\usb\twice\b", @"C:\usb"));
        Assert.Equal((PathEnd.There, @"C:\real\b", @"C:\usb\near"), Follow(@"C:\usb\near\b", @"C:\usb"));
        Assert.Equal((PathEnd.There, @"C:\real\b\c", @"C:\usb\rooted"), Follow(@"C:\usb\rooted\c", @"C:\usb"));
        Assert.Equal((PathEnd.There, @"\\?\Volume{0}\x\b", @"C:\usb\mounted"), Follow(@"C:\usb\mounted\b", @"C:\usb"));
        Assert.Equal(PathEnd.Closed, Follow(@"C:\1\b", @"C:\").Item1);
        // Windows has more names for other computers than anybody can know. The question shows all of such a path.
        Assert.Equal((PathEnd.Elsewhere, @"\\?\GLOBALROOT\Device\Mup\evil\share\b", @"C:\usb\kernel"), Follow(@"C:\usb\kernel\b", @"C:\usb"));
        Assert.Equal(@"\\?\GLOBALROOT\Device\Mup\evil\share\b", Links.RootOf(@"\\?\GLOBALROOT\Device\Mup\evil\share\b"));
        Assert.Equal((PathEnd.There, @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1\photos\b", @"C:\usb\shadow"), Follow(@"C:\usb\shadow\b", @"C:\usb"));
        // A link that hides where it leads is not opened, except for the directory that the user is in already.
        Assert.Equal(PathEnd.Closed, Follow(@"C:\usb\secret\b", @"C:\usb").Item1);
        Assert.Equal((PathEnd.There, @"C:\usb\secret\b", null), Follow(@"C:\usb\secret\b", @"C:\usb\secret"));
        // A list that itself comes from the NAS may name files there, but none on a third computer.
        Assert.Equal((PathEnd.Elsewhere, @"\\nas\photos\b", @"C:\nas"), Follow(@"C:\nas\b", @"C:\"));
        Assert.Equal((PathEnd.There, @"\\nas\photos\b", @"C:\nas"), Follow(@"C:\nas\b", @"C:\nas"));
        Assert.Equal((PathEnd.Elsewhere, @"\\evil\share\b", @"C:\nas"), Follow(@"C:\nas\away\b", @"C:\nas"));
        // Whoever has opened a directory over two computers has opened both.
        Assert.Equal((PathEnd.Elsewhere, @"\\archive\photos\2024\b", @"\\nas\photos\2024"), Follow(@"\\nas\photos\2024\b", @"\\nas\photos"));
        Assert.Equal((PathEnd.There, @"\\archive\photos\2024\b", @"\\nas\photos\2024"), Follow(@"\\nas\photos\2024\b", @"\\nas\photos\2024"));
        Assert.Equal((PathEnd.There, @"\\nas\photos\b", null), Follow(@"\\nas\photos\b", @"\\nas\photos\2024"));
        Assert.Equal((PathEnd.Elsewhere, @"\\evil\share\b", @"\\nas\photos\2024"), Follow(@"\\nas\photos\2024\away\b", @"\\nas\photos\2024"));
        // These two are about a drive of the other computer.
        Assert.Equal((PathEnd.There, @"\\nas\photos\theirs\b", null), Follow(@"\\nas\photos\theirs\b", @"\\nas\photos"));
        Assert.Equal((PathEnd.There, @"\\nas\photos\drive\b", null), Follow(@"\\nas\photos\drive\b", @"\\nas\photos"));
    }

    /// <summary>The bytes that Windows keeps with a link.</summary>
    private static byte[] LinkData(uint tag, string target, bool isRelative = false)
    {
        byte[] name = Encoding.Unicode.GetBytes(target), flags = tag == FileItem.TagSymlink ? [(byte)(isRelative ? 1 : 0), 0, 0, 0] : [];
        return [.. BitConverter.GetBytes(tag), .. BitConverter.GetBytes((ushort)(8 + flags.Length + name.Length)), 0, 0, 0, 0, .. BitConverter.GetBytes((ushort)name.Length), 0, 0, 0, 0, .. flags, .. name];
    }

    /// <summary>.NET leaves out the beginning of the unusual ones, and then they look like names beside the link.</summary>
    [Theory]
    [InlineData(@"\??\C:\real", false, @"C:\real")]
    [InlineData(@"\??\UNC\pc\share", false, @"\\pc\share")]
    [InlineData(@"\??\unc\pc\share", false, @"\\pc\share")]
    [InlineData(@"\??\Volume{0}\x", false, @"\\?\Volume{0}\x")]
    [InlineData(@"\??\GLOBALROOT\Device\Mup\pc\share", false, @"\\?\GLOBALROOT\Device\Mup\pc\share")]
    [InlineData(@"\Device\Mup\pc\share", false, @"\\?\GLOBALROOT\Device\Mup\pc\share")]
    [InlineData(@"..\unc\x", true, @"..\unc\x")]
    public void Targets_of_links_keep_their_beginning(string target, bool isRelative, string expected)
    {
        byte[] data = LinkData(FileItem.TagSymlink, target, isRelative);
        Assert.Equal(expected, NativeFind.TargetIn(data));
        if (!isRelative) Assert.Equal(expected, NativeFind.TargetIn(LinkData(FileItem.TagMountPoint, target)));
        // They can be made up, so they can end too early.
        for (int length = 0; length < data.Length; length++) Assert.Null(NativeFind.TargetIn(data.AsSpan(0, length)));
        Assert.Equal("", NativeFind.TargetIn(LinkData(0x80000017, target)));
    }

    [Fact]
    public void Targets_of_real_links_are_read()
    {
        using var temp = new TempDirectory();
        Assert.Equal(temp.Dir("real"), NativeFind.LinkTarget(temp.Junction("link", temp["real"])));
        Assert.Equal("", NativeFind.LinkTarget(temp["real"]));
        Assert.Null(NativeFind.LinkTarget(temp["gone"]));
    }

    /// <summary>An item as a directory shows it when it is a link: making real ones to files needs a privilege.</summary>
    internal static FileItem AsLink(string path) => new() { Name = PathUtil.FileName(path), FullPath = path, Attributes = FileAttributes.ReparsePoint, ReparseTag = FileItem.TagSymlink };

    /// <summary>The files are there and good, so whoever opens them finds that out.</summary>
    [Theory]
    [InlineData("elsewhere", ChecksumState.NotChecked, "a link to another computer")]
    [InlineData("many", ChecksumState.Unreadable, "too many links")] // Windows would follow them all
    [InlineData("secret", ChecksumState.Unreadable, "nobody can tell where")]
    [InlineData("good", ChecksumState.Same, "")]
    public void Lists_that_are_links_are_only_opened_when_it_is_known_where_they_lead(string kind, ChecksumState expected, string details)
    {
        using var temp = new TempDirectory();
        temp.File(@"photos\a.jpg", Digits);
        string list = temp.File(@"photos\x.md5", $"{Md5} *a.jpg"), real = temp.File("real.md5"), chain = temp["chain"];
        ChecksumSearchOperation search = Run.Ok(new ChecksumSearchOperation([NativeFind.Get(temp["photos"])!])
        {
            Prompts = new FakePrompts(),
            List = (directory, ct) => [.. NativeFind.List(directory, ct).Select(i => i.FullPath == list ? AsLink(list) : i)],
            Get = path => path == list || path.StartsWith(chain) ? AsLink(path) : NativeFind.Get(path),
            Target = path => kind switch
            {
                "elsewhere" => @"\\evil\share\x.md5",
                "many" => path == list ? chain + "1" : int.Parse(path[chain.Length..]) is < 45 and var number ? chain + (number + 1) : @"\\evil\share\x.md5",
                "good" => real,
                _ => null,
            },
        });
        if (expected == ChecksumState.Same)
        {
            Assert.Equal((@"photos\a.jpg", 0), (search.Lists.Single().Entries.Single().Name, search.Others.Count));
            return;
        }
        Assert.Empty(search.Lists);
        ChecksumResult told = search.Others.Single(r => r.Entry.Path == list);
        Assert.Equal((@"photos\x.md5", expected), (told.Entry.Name, told.State));
        Assert.Contains(details, told.Details);
    }

    /// <summary>Calculating reads files as well, and nobody sees that one in a marked directory leads to another computer.</summary>
    [Theory]
    [InlineData(@"\\evil\share\a.jpg", false, "b.jpg", 1, 0)]
    [InlineData(@"\\evil\share\a.jpg", true, "a.jpg b.jpg", 0, 0)]
    [InlineData(null, true, "b.jpg", 1, 1)]
    public void Links_to_other_computers_are_only_followed_on_request_for_new_checksums(string? target, bool connects, string saved, int skipped, int errors)
    {
        using var temp = new TempDirectory();
        temp.File(@"photos\b.jpg", Digits);
        string link = temp.File(@"photos\a.jpg", Digits);
        var prompts = new FakePrompts { Connects = connects, ErrorAnswer = ErrorChoice.Skip };
        ChecksumOperation operation = Run.Ok(new ChecksumOperation([temp["photos"]], temp["x.md5"], ChecksumKind.Md5)
        {
            Prompts = prompts, Ask = _ => null, Target = _ => target,
            List = (directory, ct) => [.. NativeFind.List(directory, ct).Select(i => i.FullPath == link ? AsLink(link) : i)],
            Get = path =>
            {
                if (!path.StartsWith(@"\\")) return path == link ? AsLink(link) : NativeFind.Get(path);
                Assert.True(connects, path);
                return new FileItem { Name = PathUtil.FileName(path), FullPath = path };
            },
        });
        Assert.Equal(saved, string.Join(' ', Checksums.Read(temp["x.md5"]).Entries.Select(e => PathUtil.FileName(e.Path))));
        Assert.Equal((skipped, errors), (operation.Skipped, prompts.Errors.Count));
        Assert.Equal(target is null ? [] : [@"\\evil\share"], prompts.Places);
    }

    /// <summary>A share connects again when it is asked, and then answers as if nothing had happened.</summary>
    [Theory]
    [InlineData(64, 1, ChecksumState.Same, 2)] // the network name is no longer available
    [InlineData(64, 9, ChecksumState.Unreadable, 2)]
    [InlineData(23, 1, ChecksumState.Unreadable, 1)] // a damaged place on the drive, which takes long to read
    public void After_a_lost_connection_a_file_is_tried_once_more(int error, int failures, ChecksumState expected, int tries)
    {
        using var temp = new TempDirectory();
        temp.File("a.txt", Digits);
        int opened = 0;
        ChecksumResult result = Run.Ok(new ChecksumCheckOperation(Parse($"{Md5} *a.txt", temp["x.md5"]).Entries)
        {
            Prompts = new FakePrompts(), Ask = _ => null,
            Calculate = (entry, progress) => opened++ < failures ? throw NativeFind.IoError(error, entry.Path) : Checksums.Of(entry.Path, entry.Kind, progress),
        }).Results.Single();
        Assert.Equal((expected, tries), (result.State, opened));
    }

    /// <summary>All files are looked for before the first one is read, which can be hours earlier.</summary>
    [Fact]
    public void A_file_that_was_out_of_reach_at_first_is_looked_for_again()
    {
        using var temp = new TempDirectory();
        temp.File("a.txt", Digits);
        ChecksumCheckOperation check = Run.Ok(new ChecksumCheckOperation(Parse($"{Md5} *a.txt\n{Md5} *b.txt\n{Md5} *c.txt", temp["x.md5"]).Entries)
        {
            Prompts = new FakePrompts(),
            Calculate = (entry, progress) => { if (entry.Name == "a.txt") temp.File("b.txt", Digits); return Checksums.Of(entry.Path, entry.Kind, progress); },
        });
        Assert.Equal("a.txt=Same b.txt=Same c.txt=Missing", States(check.Results));
        Assert.Equal((2L * Digits.Length, 2L * Digits.Length), (check.BytesTotal, check.BytesDone));
    }

    /// <summary>On a server, people often have rights for their own directory only, and open it by its path or through a link.</summary>
    [Fact]
    public void Files_below_directories_without_rights_are_checked()
    {
        using var temp = new TempDirectory();
        string photo = temp.File(@"data\dept\team\photos\sub\a.jpg", Digits), hidden = temp.MadeUpJunction(@"data\dept\hidden", @"\??\UNC\192.0.2.1\share");
        string list = temp.File(@"data\dept\team\photos\x.md5", $"{Md5} *sub/a.jpg\n{Md5} *gone.jpg\n");
        temp.Dir("work");
        temp.Junction(@"work\photos", temp[@"data\dept\team\photos"]);
        temp.Junction(@"work\data", temp["data"]);
        string behind = temp.File(@"work\y.md5", $"{Md5} *photos/sub/a.jpg\n{Md5} *photos/gone.jpg\n{Md5} *data/dept/hidden/a.jpg\n");
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData | FileSystemRights.ReadAttributes, AccessControlType.Deny);
        DirectoryInfo[] closed = [.. new[] { @"data\dept\team", @"data\dept", "data" }.Select(d => new DirectoryInfo(temp[d]))];
        void Change(DirectoryInfo directory, Action<DirectorySecurity> change)
        {
            DirectorySecurity security = directory.GetAccessControl(AccessControlSections.Access);
            change(security);
            directory.SetAccessControl(security);
        }
        // /L: the link itself. .NET would change its target.
        using (var process = Process.Start(new ProcessStartInfo("icacls.exe", $"\"{hidden}\" /deny *{rule.IdentityReference.Value}:(RA) /L") { CreateNoWindow = true, RedirectStandardOutput = true })!) process.WaitForExit();
        try
        {
            foreach (DirectoryInfo directory in closed) Change(directory, s => s.AddAccessRule(rule));
            Assert.Throws<UnauthorizedAccessException>(() => File.GetAttributes(temp[@"data\dept"]));
            Assert.Throws<UnauthorizedAccessException>(() => File.GetAttributes(hidden));
            Assert.Equal([ChecksumState.Same, ChecksumState.Missing], Check(list).Select(r => r.State));
            // Nobody sees that "hidden" is a link, but whoever opens the file would be led to another computer.
            Assert.Equal([ChecksumState.Same, ChecksumState.Missing, ChecksumState.Unreadable], Check(behind).Select(r => r.State));
            foreach (string root in new[] { temp.Path, temp.Network(".") is { } network ? Path.GetDirectoryName(network)! : temp.Path })
            {
                Assert.True(NativeFind.HasNoLinkOnTheWay(root + photo[temp.Path.Length..]));
                Assert.True(NativeFind.HasNoLinkOnTheWay(root + hidden[temp.Path.Length..]));
                Assert.False(NativeFind.HasNoLinkOnTheWay(root + hidden[temp.Path.Length..] + @"\a.jpg"));
            }

            // The same for calculating.
            string link = temp.File(@"work\b.jpg");
            ChecksumOperation operation = Run.Ok(new ChecksumOperation([link], temp["new.md5"], ChecksumKind.Md5) { Prompts = new FakePrompts(), Get = path => path == link ? AsLink(link) : NativeFind.Get(path), Target = _ => photo });
            Assert.Equal((1, 0), (operation.Saved, operation.Skipped));
        }
        finally
        {
            foreach (DirectoryInfo directory in closed.Reverse()) Change(directory, s => s.RemoveAccessRuleSpecific(rule));
        }
    }

    /// <summary>Some servers open only a directory further down. The panel shows it, so its files can be read.</summary>
    [Fact]
    public void A_share_whose_root_cannot_be_opened_is_not_given_up()
    {
        const string root = @"\\cloud\DavWWWRoot", directory = root + @"\dav\me";
        var asked = new List<string>();
        ChecksumCheckOperation check = Run.Ok(new ChecksumCheckOperation(Parse($"{Md5} *a.jpg\n{Md5} *sub/b.jpg", directory + @"\x.md5").Entries)
        {
            Prompts = new FakePrompts(), Ask = place => { asked.Add(place); return place == root ? "the root is closed" : null; },
            Get = path => new FileItem { Name = PathUtil.FileName(path), FullPath = path, Attributes = path.EndsWith(".jpg") ? 0 : FileAttributes.Directory },
            Calculate = (_, _) => Md5,
        });
        Assert.Equal("a.jpg=Same sub/b.jpg=Same", States(check.Results).Replace('\\', '/'));
        Assert.Equal([directory], asked);
    }

    /// <summary>Other programs name the files behind a link in their lists. These are checked, so the link must not count as left out.</summary>
    [Fact]
    public void Links_whose_files_have_checksums_do_not_count_as_not_checked()
    {
        using var temp = new TempDirectory();
        temp.File(@"photos\a.jpg", Digits);
        temp.File(@"else\b.jpg", Digits);
        temp.Junction(@"photos\2024", temp["else"]);
        temp.Junction(@"photos\2025", temp["else"]);
        temp.File(@"photos\x.md5", $"{Md5} *a.jpg\n{Md5} *2024/b.jpg\n");
        ChecksumSearchOperation search = Run.Ok(new ChecksumSearchOperation([NativeFind.Get(temp["photos"])!]) { Prompts = new FakePrompts() });
        Assert.Equal([(@"photos\2025", "a link, not looked through")], search.Others.Select(r => (r.Entry.Name, r.Details)));
        Assert.All(Run.Ok(new ChecksumCheckOperation(search.Lists.Single().Entries) { Prompts = new FakePrompts() }).Results, r => Assert.Equal(ChecksumState.Same, r.State));
    }

    /// <summary>What is behind a link that a list names is a part of the directory, so a new file there must not go unnoticed.</summary>
    [Fact]
    public void A_link_that_a_list_names_is_looked_through()
    {
        using var temp = new TempDirectory();
        foreach (string name in new[] { @"photos\a.jpg", @"else\b.jpg", @"else\c.jpg", @"else\new.jpg", @"else\sub\newer.jpg" }) temp.File(name, Digits);
        temp.Junction(@"photos\2024", temp["else"]);
        temp.Junction(@"else\back", temp["photos"]);
        temp.Junction(@"else\other", temp["else"]);
        string away = temp.Junction(@"photos\away", temp.Dir("away"));
        temp.File(@"photos\x.md5", string.Concat(new[] { "a.jpg", "2024/b.jpg", "2024/back/a.jpg", "away/z.jpg" }.Select(n => $"{Md5} *{n}\n")));
        temp.File(@"else\own.md5", $"{Md5} *c.jpg\n"); // it counts like any other
        ChecksumSearchOperation search = Run.Ok(new ChecksumSearchOperation([NativeFind.Get(temp["photos"])!])
        {
            Prompts = new FakePrompts(), Target = link => link == away ? @"\\pc\share" : NativeFind.LinkTarget(link),
        });
        Assert.Equal([(@"photos\2024\new.jpg", "no checksum"), (@"photos\2024\other", "a link, not looked through"), (@"photos\2024\sub\newer.jpg", "no checksum"), (@"photos\away", @"a link to another computer: \\pc\share")],
            search.Others.Select(r => (r.Entry.Name, r.Details)).OrderBy(r => r.Name, StringComparer.Ordinal));
        Assert.Equal([@"photos\2024\b.jpg", @"photos\2024\back\a.jpg", @"photos\2024\c.jpg", @"photos\a.jpg", @"photos\away\z.jpg"], search.Lists.SelectMany(l => l.Entries).Select(e => e.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>All entries were gone through once for each directory. With a link in each, they still are gone through only once.</summary>
    [Fact]
    public void Many_directories_are_looked_through_quickly()
    {
        using var temp = new TempDirectory();
        const int count = 400;
        temp.Dir("else");
        string names = string.Concat(Enumerable.Range(0, count).Select(i => $"{Md5} *{i}.jpg\n"));
        for (int i = 0; i < count; i++) temp.File($@"albums\{i}\x.md5", names);
        temp.Junction(@"albums\0\link", temp["else"]);
        long started = Environment.TickCount64;
        ChecksumSearchOperation search = Run.Ok(new ChecksumSearchOperation(NativeFind.List(temp["albums"])) { Prompts = new FakePrompts() });
        Assert.InRange(Environment.TickCount64 - started, 0, 3000);
        Assert.Equal((count, @"0\link"), (search.Lists.Count, search.Others.Single().Entry.Name));
    }

    /// <summary>A share connects again when it is asked. The first look at a marked link must not be the last one.</summary>
    [Fact]
    public void After_a_lost_connection_a_link_is_followed_once_more()
    {
        using var temp = new TempDirectory();
        // Windows gives an error for this name, which stands for the one of a lost connection.
        string link = temp["best?"], photos = temp.Dir("photos");
        int looked = 0;
        var listed = new List<string>();
        ChecksumSearchOperation search = Run.Ok(new ChecksumSearchOperation([new FileItem { Name = "best?", FullPath = link, Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint, ReparseTag = FileItem.TagSymlink }])
        {
            Prompts = new FakePrompts(), Ask = _ => null, Target = _ => photos, List = (directory, _) => { listed.Add(directory); return []; },
            Get = path => path != link ? NativeFind.Get(path) : looked++ == 0 ? null : AsLink(link),
        });
        Assert.Equal("best?=NotChecked", States(search.Others));
        Assert.Equal((2, link), (looked, listed.Single()));
    }

    /// <summary>Windows may need half a minute to find out that a computer does not answer.</summary>
    [Theory]
    [InlineData(ErrorChoice.SkipAll, 1, 0)]
    [InlineData(ErrorChoice.Skip, 1, 0)]
    [InlineData(ErrorChoice.Retry, 2, 3)]
    public void A_computer_that_does_not_answer_is_waited_for_once(ErrorChoice answer, int waited, int saved)
    {
        using var temp = new TempDirectory();
        string[] links = [.. "abc".Select(c => temp.File($@"photos\{c}.md5", Digits))], files = [.. links.Select(l => temp.File(PathUtil.FileName(l)[..1] + ".jpg", Digits))];
        int asked = 0;
        FileItem? Get(string path) => path.StartsWith(@"\\") || links.Contains(path) || files.Contains(path) ? path.StartsWith(@"\\") ? new FileItem { Name = PathUtil.FileName(path), FullPath = path } : AsLink(path) : NativeFind.Get(path);
        string? Ask(string place) => place.StartsWith(@"\\nas") && asked++ == 0 ? "no answer" : null;
        ChecksumOperation operation = Run.Ok(new ChecksumOperation(files, temp["x.md5"], ChecksumKind.Md5)
        {
            Prompts = new FakePrompts { Connects = true, ErrorAnswer = answer }, Get = Get, Ask = Ask, Target = link => @"\\nas\photos\" + PathUtil.FileName(link),
        });
        Assert.Equal((waited, saved, 3 - saved), (asked, operation.Saved, operation.Skipped));

        // The same for marked lists. There the result tells it, and nobody is asked about errors.
        asked = 0;
        ChecksumListsOperation lists = Run.Ok(new ChecksumListsOperation([.. links.Select(AsLink)]) { Prompts = new FakePrompts { Connects = true }, Get = Get, Ask = Ask, Target = link => @"\\nas\photos\" + PathUtil.FileName(link) });
        Assert.Equal((1, 0), (asked, lists.Lists.Count));
        Assert.Equal("a.md5=Unreadable b.md5=Unreadable c.md5=Unreadable", States(lists.Others));
        Assert.Contains("no answer", lists.Others[2].Details);
    }

    [Theory]
    [InlineData(false, 1, "b.md5=NotChecked")]
    [InlineData(true, 2, "")]
    public void Marked_lists_that_are_links_to_other_computers_are_only_read_on_request(bool connects, int read, string others)
    {
        using var temp = new TempDirectory();
        string[] files = [temp.File("a.md5", $"{Md5} *a.jpg"), temp.File("b.md5", $"{Md5} *b.jpg")];
        var prompts = new FakePrompts { Connects = connects };
        ChecksumListsOperation lists = Run.Ok(new ChecksumListsOperation([NativeFind.Get(files[0])!, AsLink(files[1])])
        {
            Prompts = prompts, Ask = _ => null, Target = _ => @"\\nas\photos\b.md5",
            Get = path => path.StartsWith(@"\\") ? new FileItem { Name = PathUtil.FileName(path), FullPath = path } : path == files[1] ? AsLink(path) : NativeFind.Get(path),
        });
        Assert.Equal((read, others), (lists.Lists.Count, States(lists.Others)));
        Assert.Equal([@"\\nas\photos"], prompts.Places);
    }

    /// <summary>In a directory that tells upper and lower case apart, "DIR" can be a link beside an ordinary "dir".</summary>
    [Fact]
    public void Names_that_differ_only_in_case_are_different_links()
    {
        using var temp = new TempDirectory();
        using (var process = Process.Start(new ProcessStartInfo("fsutil.exe", $"file setCaseSensitiveInfo \"{temp.Dir("photos")}\" enable") { CreateNoWindow = true, RedirectStandardOutput = true })!)
        {
            process.WaitForExit();
            if (process.ExitCode != 0) return; // Windows without this
        }
        temp.File(@"photos\dir\a.jpg", Digits);
        string link = temp.MadeUpJunction(@"photos\DIR", @"\??\UNC\192.0.2.1\share"), list = temp.File(@"photos\x.md5", $"{Md5} *dir/a.jpg\n{Md5} *DIR/a.jpg\n{Md5} *DIR/b.jpg\n");
        Assert.Equal(["DIR", "dir"], Directory.GetDirectories(temp["photos"]).Select(d => PathUtil.FileName(d)).Order(StringComparer.Ordinal));
        var prompts = new FakePrompts();
        ChecksumCheckOperation check = Run.Ok(new ChecksumCheckOperation(Checksums.Read(list).Entries) { Prompts = prompts });
        Assert.Equal([ChecksumState.Same, ChecksumState.NotChecked, ChecksumState.NotChecked], check.Results.Select(r => r.State));
        Assert.Equal([@"\\192.0.2.1\share"], prompts.Places);
        Assert.Contains(link, check.Results[1].Details);
    }

    /// <summary>A link with the name of the temporary file would lead the new list elsewhere, even to another computer.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Lists_are_not_written_through_links(bool single)
    {
        using var temp = new TempDirectory();
        string file = temp.File("a.jpg", Digits), other = temp.File("other", "mine"), list = temp[single ? "x.md5" : "a.jpg.md5"];
        temp.HardLink(PathUtil.FileName(list) + ".~tmp", other);
        Make(single ? list : null, ChecksumKind.Md5, new FakePrompts(), file);
        Assert.Equal(("mine", ChecksumState.Same), (File.ReadAllText(other), Check(list).Single().State));
        Assert.Equal(3, Directory.GetFiles(temp.Path).Length);

        // An old list that is a link is replaced itself. This one needs a privilege.
        try { File.CreateSymbolicLink(temp["y.md5"], @"\\192.0.2.1\share\y.md5"); } catch (IOException) { return; }
        Make(temp["y.md5"], ChecksumKind.Md5, new FakePrompts(), file);
        Assert.Null(new FileInfo(temp["y.md5"]).LinkTarget);
    }

    [Theory]
    [InlineData(false, ChecksumState.NotChecked, "")]
    [InlineData(true, ChecksumState.Same, "link/a.txt")]
    public void Files_behind_a_link_to_another_computer_are_only_read_on_request(bool connects, ChecksumState expected, string opened)
    {
        using var temp = new TempDirectory();
        temp.File("b.txt", Digits);
        string link = temp.Junction("link", temp.Dir("real")), read = "";
        var asked = new List<string>();
        var prompts = new FakePrompts { Connects = connects };
        List<ChecksumResult> results = Run.Ok(new ChecksumCheckOperation(Parse($"{Md5} *link/a.txt\n{Md5} *b.txt", temp["x.md5"]).Entries)
        {
            Prompts = prompts, Ask = _ => null, Target = _ => @"\\pc\share",
            Get = path => { if (!path.StartsWith(@"\\")) return NativeFind.Get(path); asked.Add(path); return new FileItem { Name = "a.txt", FullPath = path }; },
            Calculate = (entry, progress) => { if (entry.Name == "b.txt") return Checksums.Of(entry.Path, entry.Kind, progress); read += entry.Name; return Md5; },
        }).Results;
        Assert.Equal([expected, ChecksumState.Same], results.Select(r => r.State));
        Assert.Equal((opened, connects ? 1 : 0), (read, asked.Count));
        Assert.Equal([@"\\pc\share"], prompts.Places);
        if (!connects) Assert.Equal($@"the link ""{link}"" leads to ""\\pc\share\a.txt"": on another computer", results[0].Details);

        // The same for a marked directory: it is not even listed.
        ChecksumSearchOperation search = Run.Ok(new ChecksumSearchOperation([NativeFind.Get(link)!]) { Prompts = prompts, Target = _ => @"\\pc\share" });
        Assert.Equal((ChecksumState.NotChecked, @"a link to another computer: \\pc\share"), (search.Others.Single().State, search.Others[0].Details));
    }

    /// <summary>Their files can have checksums although no list was marked, as "One file next to each" makes them.</summary>
    [Fact]
    public void Directories_are_looked_through_for_checksums()
    {
        using var temp = new TempDirectory();
        foreach (string name in new[] { @"photos\a.jpg", @"photos\sub\b.jpg", @"photos\new.jpg", @"docs\c.txt", @"docs\checksum", @"locked\d.txt", @"locked\d.txt.md5" }) temp.File(name, Digits);
        Make(null, ChecksumKind.Md5, new FakePrompts(), temp[@"photos\a.jpg"], temp[@"photos\sub"]);
        temp.Junction(@"photos\sub\loop", temp["photos"]);
        FileItem[] marked = [.. new[] { "photos", @"photos\sub", "docs", "locked" }.Select(n => NativeFind.Get(temp[n])!)];
        ChecksumSearchOperation Search(int most = 100) => Run.Ok(new ChecksumSearchOperation(marked) { Prompts = new FakePrompts(), MostEntries = most });
        using (File.Open(temp[@"locked\d.txt.md5"], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ChecksumSearchOperation search = Search();
            Assert.Equal([(@"photos\a.jpg", temp[@"photos\a.jpg"]), (@"photos\sub\b.jpg", temp[@"photos\sub\b.jpg"])], search.Lists.SelectMany(l => l.Entries).Select(e => (e.Name, e.Path)));
            // Where nothing has a checksum, the directory stands for its files.
            Assert.Equal([@"docs=NotChecked", @"locked=NotChecked", @"locked\d.txt.md5=Unreadable", @"photos\new.jpg=NotChecked", @"photos\sub\loop=NotChecked"], States(search.Others).Split(' ').Order(StringComparer.Ordinal));
            Assert.Equal("a link, not looked through", search.Others.Single(r => r.Entry.Name.EndsWith("loop")).Details);
        }
        // All lists together are not larger than a single one may be.
        ChecksumSearchOperation limited = Search(most: 1);
        Assert.Single(limited.Lists);
        Assert.Contains("too many files", limited.Others.First(r => r.State == ChecksumState.Unreadable).Details);
        // A link that is marked itself is looked through, and is not mentioned as one that was not.
        marked = [NativeFind.Get(temp[@"photos\sub"])!, NativeFind.Get(temp[@"photos\sub\loop"])!];
        ChecksumSearchOperation loop = Search();
        Assert.Equal([@"sub\b.jpg", @"loop\a.jpg", @"loop\sub\b.jpg"], loop.Lists.SelectMany(l => l.Entries).Select(e => e.Name));
        Assert.Equal([@"loop\new.jpg", @"loop\sub\loop"], loop.Others.Select(r => r.Entry.Name));
    }

    /// <summary>One line of a made-up list must not keep all others from being checked.</summary>
    [Fact]
    public void A_list_can_name_the_directories_above_it()
    {
        using var temp = new TempDirectory();
        temp.File(@"photos\a.jpg", Digits);
        temp.File(@"photos\x.md5", $"{Md5} *a.jpg\n{Md5} *..\n{Md5} *.\n{Md5} *../..\n");
        ChecksumSearchOperation search = Run.Ok(new ChecksumSearchOperation([NativeFind.Get(temp["photos"])!]) { Prompts = new FakePrompts() });
        ChecksumCheckOperation check = Run.Ok(new ChecksumCheckOperation(search.Lists.Single().Entries) { Prompts = new FakePrompts() });
        Assert.Equal([(@"photos\a.jpg", ChecksumState.Same), (temp.Path, ChecksumState.Missing), ("photos", ChecksumState.Missing), (Path.GetDirectoryName(temp.Path)!, ChecksumState.Missing)],
            check.Results.Select(r => (r.Entry.Name, r.State)));
        Assert.Equal((@"C:\", "a"), (Checksums.NameIn(@"C:\", @"C:\"), Checksums.NameIn(@"C:\", @"C:\a")));
    }

    [Fact]
    public void What_cannot_be_read_is_asked_about_and_left_out()
    {
        using var temp = new TempDirectory();
        string a = temp.File("a.txt", Digits), locked = temp.File("b.txt");
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ChecksumOperation operation = Make(temp["x.md5"], ChecksumKind.Md5, prompts, a, locked);
            Assert.Equal((1, 1, $"{Md5} *a.txt\n"), (operation.Skipped, operation.Saved, File.ReadAllText(temp["x.md5"])));

            var cancelled = new ChecksumOperation([a, locked], temp["y.md5"], ChecksumKind.Md5) { Prompts = new FakePrompts() };
            cancelled.Run();
            Assert.Equal((OperationState.Cancelled, false), (cancelled.State, File.Exists(temp["y.md5"])));
        }
    }
}

[Collection("ui")]
public sealed class ChecksumWindowTests(UiThread ui)
{
    [Fact]
    public Task Checksums_are_calculated_and_checked_in_the_window() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(t => { t.File(@"left\a.txt", "123456789"); t.File(@"left\b.txt", "b"); t.File(@"left\sub\c.txt", "c"); });
        MainWindow main = test.Main;
        FilePanel panel = main.Left_;
        panel.Mark(i => !i.IsParent, true, includeDirectories: true);

        await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumCalc"));
        ChecksumDialog dialog = await Ui.Window<ChecksumDialog>();
        TextBox name = Ui.All<TextBox>(dialog).First();
        Assert.Equal(test.Temp[@"left\left.sha256"], name.Text);
        Ui.All<ComboBox>(dialog).Single().SelectedIndex = 4;
        Assert.Equal(test.Temp[@"left\left.md5"], name.Text);
        await Ui.Shot(dialog, "checksums");
        await Ui.Click(dialog, "Calculate");
        await Ui.Until(() => panel.Current?.Name == "left.md5", "the new list under the cursor");
        Assert.Equal(ChecksumKind.Md5, main.Session.Checksum);
        Assert.Equal(3, File.ReadAllLines(test.Temp[@"left\left.md5"]).Length);

        // Everything is as it was.
        panel.Mark(_ => true, false, includeDirectories: true);
        panel.SelectName("left.md5");
        await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumVerify"));
        ChecksumWindow window = await Ui.Window<ChecksumWindow>();
        Assert.Contains(Ui.All<TextBlock>(window), t => t.Text == "All 3 files are unchanged.");
        await Ui.Click(window, "Close");

        // Now one has changed and one is gone. They come first, and one leads to the file.
        File.WriteAllText(test.Temp[@"left\sub\c.txt"], "changed");
        File.Delete(test.Temp[@"left\b.txt"]);
        await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumVerify"));
        window = await Ui.Window<ChecksumWindow>();
        Assert.Contains(Ui.All<TextBlock>(window), t => t.Text == "1 changed, 1 missing, 1 of 3 unchanged");
        await Ui.Shot(window, "checksum-results");
        await Ui.Click(window, "Go to file");
        await Ui.Until(() => panel.Tab.Path == test.Temp[@"left\sub"] && panel.Current?.Name == "c.txt", "the changed file");
        window.Close();

        // Replacing the list would hide that, so it is asked about.
        await panel.NavigateAsync(test.Temp["left"]);
        panel.Mark(i => !i.IsParent, true, includeDirectories: true);
        await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumCalc"));
        await Ui.Click(await Ui.Window<ChecksumDialog>(), "Calculate");
        await Ui.Click(await Ui.Window<MessageDialog>(), "Cancel");
        Assert.Equal(3, File.ReadAllLines(test.Temp[@"left\left.md5"]).Length);
    });

    [Fact]
    public Task A_file_is_compared_with_a_checksum_from_elsewhere() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(t => { t.File(@"left\a.txt", "123456789"); t.File(@"left\b.txt", "b"); t.File(@"left\b.txt.sfv", "b.txt 71beeff9"); });
        MainWindow main = test.Main;
        main.Left_.SelectName("a.txt");
        foreach (var (typed, answer) in new[] { ("SHA1: F7C3BC1D808E04732ADF679965CCC34CA7AE3441", "The checksum is right: the file is unchanged."), ("cbf43927", "1 changed, 0 of 1 unchanged") })
        {
            await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumVerify"));
            InputDialog input = await Ui.Window<InputDialog>();
            Ui.All<TextBox>(input).First().Text = typed;
            await Ui.Click(input, "OK");
            ChecksumWindow window = await Ui.Window<ChecksumWindow>();
            Assert.Contains(Ui.All<TextBlock>(window), t => t.Text == answer);
            window.Close();
        }
        // One that has a list of its own is compared with that, without a question.
        main.Left_.SelectName("b.txt");
        await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumVerify"));
        ChecksumWindow result = await Ui.Window<ChecksumWindow>();
        Assert.Contains(Ui.All<TextBlock>(result), t => t.Text == "The checksum is right: the file is unchanged.");
        result.Close();

        // Marked together, the one without a checksum must not look unchanged.
        main.Left_.Mark(i => !i.IsParent && !Checksums.IsList(i.Name), true);
        await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumVerify"));
        result = await Ui.Window<ChecksumWindow>();
        Assert.Contains(Ui.All<TextBlock>(result), t => t.Text == "1 not checked, 1 of 2 unchanged");
        Assert.Contains(Ui.All<TextBlock>(result), t => t.Text == "no checksum");
        result.Close();
        // The same when a list is marked that names only one of them.
        test.Temp.File(@"left\a.md5", "25f9e794323b453885f5181f1b624d0b *a.txt");
        test.Temp.File(@"left\c.txt", "c");
        await main.Left_.RefreshAsync();
        main.Left_.Mark(i => !i.IsParent && i.Name != "b.txt.sfv", true);
        await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumVerify"));
        result = await Ui.Window<ChecksumWindow>();
        Assert.Contains(Ui.All<TextBlock>(result), t => t.Text == "1 not checked, 2 of 3 unchanged");
        result.Close();
    });

    [Fact]
    public Task Marked_directories_are_checked_with_the_checksums_in_them() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(t => { t.File(@"left\photos\a.jpg"); t.File(@"left\photos\sub\b.jpg"); t.File(@"left\a.txt"); });
        MainWindow main = test.Main;
        main.Left_.Mark(i => !i.IsParent, true, includeDirectories: true);
        await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumCalc"));
        ChecksumDialog dialog = await Ui.Window<ChecksumDialog>();
        CheckBox separate = Ui.All<CheckBox>(dialog).Single();
        separate.IsChecked = true;
        await Ui.Click(dialog, "Calculate");
        await Ui.Until(() => test.LeftNames.Contains("a.txt.sha256"), "the checksums");
        async Task Shows(string headline)
        {
            await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumVerify"));
            ChecksumWindow window = await Ui.Window<ChecksumWindow>();
            Assert.Contains(Ui.All<TextBlock>(window), t => t.Text == headline);
            window.Close();
        }
        main.Left_.Mark(_ => true, false, includeDirectories: true);
        main.Left_.Mark(i => i.Name is "photos" or "a.txt", true, includeDirectories: true);
        await Shows("All 3 files are unchanged.");

        // The directory alone, with a file that came later.
        test.Temp.File(@"left\photos\new.jpg");
        main.Left_.Mark(_ => true, false, includeDirectories: true);
        main.Left_.SelectName("photos");
        await Shows("1 not checked, 2 of 3 unchanged");

        // The question comes when the user may be typing something else already: Enter must not connect.
        test.Temp.File(@"left\photos\sub\made up.md5", $"25f9e794323b453885f5181f1b624d0b *//192.0.2.1/share/a\n");
        await Ui.Post(() => _ = main.RunCommandAsync("cm_CheckSumVerify"));
        MessageDialog question = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(question), t => t.Text.Contains(@"\\192.0.2.1\share"));
        Assert.Equal("Cancel", Ui.All<Button>(question).Single(b => b.IsDefault).Content);
        await Ui.Click(question, "Cancel");
        ChecksumWindow result = await Ui.Window<ChecksumWindow>();
        Assert.Contains(Ui.All<TextBlock>(result), t => t.Text == "2 not checked, 2 of 4 unchanged");
        result.Close();
    });

    /// <summary>It may take an hour, and the user goes on in the meantime.</summary>
    [Fact]
    public Task The_cursor_stays_where_the_user_has_moved_it() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(t => { t.File(@"left\a.txt"); t.File(@"left\b.txt"); t.File(@"left\c.txt"); });
        FilePanel panel = test.Main.Left_;
        panel.Mark(i => i.Name is "a.txt" or "b.txt", true);
        panel.SelectName("a.txt");
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_CheckSumCalc"));
        ChecksumDialog dialog = await Ui.Window<ChecksumDialog>();
        Ui.All<TextBox>(dialog).First().Text = "photos december";
        using (File.Open(test.Temp[@"left\b.txt"], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Ui.Click(dialog, "Calculate");
            MessageDialog question = await Ui.Window<MessageDialog>();
            panel.SelectName("c.txt");
            await Ui.Click(question, "Skip");
            await Ui.Until(() => Application.Current.Windows.OfType<MessageDialog>().Any(m => m != question), "the number of files that were left out");
        }
        await Ui.Click(Application.Current.Windows.OfType<MessageDialog>().Single(), "OK");
        await Ui.Until(() => test.LeftNames.Contains("photos december.sha256"), "the new list");
        await Task.Delay(200);
        Assert.Equal("c.txt", panel.Current?.Name);
    });

    [Fact]
    public Task Names_are_suggested_that_can_be_written() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync();
        FilePanel panel = test.Main.Left_;
        async Task Suggests(string expected)
        {
            await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_CheckSumCalc"));
            ChecksumDialog dialog = await Ui.Window<ChecksumDialog>();
            Assert.Equal(expected, Ui.All<TextBox>(dialog).First().Text);
            await Ui.Click(dialog, "Cancel");
            await Ui.Until(() => !Application.Current.Windows.OfType<ChecksumDialog>().Any(), "the closed dialog");
        }
        // Between the shares of a computer there are no files.
        panel.ListPlace = (path, _, _) => new Listing(path, LocationKind.Server, [new FileItem { Name = "share", FullPath = @"\\pc\share", Attributes = FileAttributes.Directory }, FileItem.Parent(@"\\", 0, 0)]);
        Assert.True(await panel.NavigateAsync(@"\\pc"));
        panel.SelectName("share");
        await Suggests(test.Temp[@"right\share.sha256"]);
        // The title of a share is its whole path.
        if (test.Temp.Network("left") is not { } network) return;
        string root = Path.GetPathRoot(network)!;
        Listing Root(string path) => new(path, LocationKind.Disk, [.. new[] { "a", "b" }.Select(n => new FileItem { Name = n, FullPath = PathUtil.Combine(root, n), Attributes = FileAttributes.Normal })]);
        (panel.ListPlace, panel.ListDirectory) = ((path, _, _) => Root(path), (path, _) => Root(path));
        Assert.True(await panel.NavigateAsync(root));
        panel.Mark(i => !i.IsParent, true);
        await Suggests($@"{root}\{PathUtil.FileName(root)}.sha256");
    });
}
