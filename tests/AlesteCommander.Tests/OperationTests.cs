using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using AlesteCommander.Core.Archives;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Tests;

public class OperationTests
{
    private static TransferOperation Transfer(FakePrompts prompts, bool move, params (string, string)[] items) =>
        new(items.Select(i => new TransferItem(i.Item1, i.Item2)).ToList(), move) { Prompts = prompts };

    [Fact]
    public void Copy_tree_keeps_contents_times_and_attributes()
    {
        using var temp = new TempDirectory();
        temp.File(@"src\a.txt", "hello");
        temp.File(@"src\deep\b.bin", new string('x', 100_000));
        temp.Dir(@"src\empty");
        var stamp = new DateTime(2020, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(temp[@"src\a.txt"], stamp);
        File.SetAttributes(temp[@"src\a.txt"], FileAttributes.ReadOnly);
        Directory.SetLastWriteTimeUtc(temp[@"src\deep"], stamp);

        var operation = Run.Ok(Transfer(new FakePrompts(), false, (temp["src"], temp["dst"])));

        Assert.Equal("hello", File.ReadAllText(temp[@"dst\a.txt"]));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(temp[@"dst\a.txt"]));
        Assert.True(File.GetAttributes(temp[@"dst\a.txt"]).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(stamp, Directory.GetLastWriteTimeUtc(temp[@"dst\deep"]));
        Assert.True(Directory.Exists(temp[@"dst\empty"]));
        Assert.True(File.Exists(temp[@"src\a.txt"]));
        Assert.Equal((2, 100_005L, 100_005L), (operation.FilesDone, operation.BytesDone, operation.BytesTotal));
    }

    private static TransferOperation Verified(FakePrompts prompts, bool move, string source, string target, Action<string>? copied = null) =>
        new([new TransferItem(source, target)], move) { Prompts = prompts, Verify = true, Copied = copied };

    [Theory]
    [InlineData("a.txt", 1, "a.txt")]
    [InlineData("no ending. Then more", 1, "no ending. Then more")]
    [InlineData("*.mp3", 1, "жжж.mp3")]
    [InlineData("*.mp3", 12, "жжж (12).mp3")]
    [InlineData("*. More of it", 1, "жжж")]
    [InlineData(".*", 1, "жжж")]
    public void Long_names_keep_their_endings(string name, int number, string expected)
    {
        string shorter = LongNames.Shorten(name.Replace("*", new string('ж', 200)), number);
        Assert.InRange(LongNames.Bytes(shorter), 1, 255);
        if (!name.Contains('*')) { Assert.Equal(expected, shorter); return; }
        Assert.InRange(LongNames.Bytes(shorter), 254, 255); // no more is cut than needed
        Assert.EndsWith(expected, shorter);
    }

    [Fact]
    public void Long_names_are_not_cut_in_the_middle_of_a_letter()
    {
        const string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467"; // one letter on the screen, 18 bytes
        string shorter = LongNames.Shorten(string.Concat(Enumerable.Repeat(family, 20)) + ".jpg");
        Assert.Equal(string.Concat(Enumerable.Repeat(family, 13)) + ".jpg", shorter);
        Assert.Equal("dots.mp3", LongNames.Shorten("dots" + new string('.', 300) + ".mp3"));
    }

    [Fact]
    public void Errors_tell_that_a_name_is_too_long()
    {
        using var temp = new TempDirectory();
        temp.File("a.txt", "a");
        temp.File("b.txt", "b");
        string name = new('n', 300);
        foreach (bool move in new[] { false, true })
        {
            var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
            TransferOperation operation = Transfer(prompts, move, (temp["a.txt"], temp[$@"to{move}\{name}"]), (temp["b.txt"], temp[$@"to{move}\b.txt"]));
            operation.Run();
            Assert.Contains("The name is too long: it has 300 characters, and 255 are possible.", Assert.Single(prompts.Errors));
            Assert.Equal((OperationState.Completed, 1, true, "b"), (operation.State, operation.Skipped, File.Exists(temp["a.txt"]), File.ReadAllText(temp[$@"to{move}\b.txt"])));
        }

        // Windows would allow this one. Whether the drive does is not known, so the message of Windows stays.
        string bytes = $@"X:\d\{new string('ж', 130)}";
        Assert.Contains("The name may be too long: it has 260 bytes", LongNames.Explain("Wrong name.", 123, bytes));
        Assert.StartsWith("Wrong name.", LongNames.Explain("Wrong name.", 123, bytes));
        string told = LongNames.Explain("Wrong name.", 123, bytes);
        Assert.Equal(told, LongNames.Explain(told, 123, bytes));
        Assert.Equal("Denied.", LongNames.Explain("Denied.", 5, bytes));
        Assert.Equal("Wrong name.", LongNames.Explain("Wrong name.", 123, @"X:\d\a?"));
    }

    [Fact]
    public void Verified_copies_are_the_same()
    {
        using var temp = new TempDirectory();
        var random = new Random(1);
        // Sizes around the blocks and sectors in which copies are read back.
        int[] sizes = [0, 1, 4095, 4096, 4097, (1 << 20) - 1, 1 << 20, (1 << 20) + 1, 3_000_000];
        foreach (int size in sizes)
        {
            byte[] content = new byte[size];
            random.NextBytes(content);
            Directory.CreateDirectory(temp["src"]);
            File.WriteAllBytes(temp[$@"src\{size}.bin"], content);
        }
        var checkedFiles = new List<string>();
        TransferOperation operation = Run.Ok(Verified(new FakePrompts(), false, temp["src"], temp["dst"], checkedFiles.Add));
        Assert.Equal(sizes.Length, checkedFiles.Count);
        Assert.Equal((2L * sizes.Sum(), 2L * sizes.Sum(), "Copy"), (operation.BytesDone, operation.BytesTotal, operation.Title));
        foreach (int size in sizes) Assert.Equal(File.ReadAllBytes(temp[$@"src\{size}.bin"]), File.ReadAllBytes(temp[$@"dst\{size}.bin"]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2_999_999)]
    public void A_damaged_copy_is_noticed(int position)
    {
        using var temp = new TempDirectory();
        string source = temp.File("a.bin", new string('x', 3_000_000)), target = temp["b.bin"];
        File.SetAttributes(source, FileAttributes.ReadOnly);
        int damaged = 0, limit = 1;
        void Damage(string copy)
        {
            if (damaged++ >= limit) return;
            File.SetAttributes(copy, FileAttributes.Normal);
            using FileStream stream = File.OpenWrite(copy);
            stream.Position = position;
            stream.WriteByte((byte)'y');
        }

        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Retry };
        Run.Ok(Verified(prompts, false, source, target, Damage));
        Assert.Contains("not the same", Assert.Single(prompts.Errors));
        Assert.Equal(File.ReadAllText(source), File.ReadAllText(target)); // the second attempt was good

        File.SetAttributes(target, FileAttributes.Normal);
        File.Delete(target);
        (damaged, limit) = (0, int.MaxValue);
        TransferOperation operation = Run.Ok(Verified(new FakePrompts { ErrorAnswer = ErrorChoice.Skip }, false, source, target, Damage));
        Assert.Equal((1, false), (operation.Skipped, File.Exists(target))); // nobody shall take it for a good one
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void Moving_deletes_the_original_only_after_verifying()
    {
        using var temp = new TempDirectory();
        string source = temp.File("a.bin", "content");
        if (temp.Network("b.bin"[..0]) is not { } share) return; // needs another volume
        string target = PathUtil.Combine(share, "b.bin");
        void Damage(string copy) => File.WriteAllText(copy, "kontent");
        Run.Ok(Verified(new FakePrompts { ErrorAnswer = ErrorChoice.Skip }, true, source, target, Damage));
        Assert.Equal((true, false), (File.Exists(source), File.Exists(target)));
        Run.Ok(Verified(new FakePrompts(), true, source, target, _ => Assert.True(File.Exists(source))));
        Assert.Equal((false, "content"), (File.Exists(source), File.ReadAllText(target)));
    }

    [Theory]
    [InlineData(ConflictChoice.Overwrite, "new", null)]
    [InlineData(ConflictChoice.Skip, "old", null)]
    [InlineData(ConflictChoice.RenameAll, "old", "a (2).txt")]
    [InlineData(ConflictChoice.Rename, "old", "other.txt")]
    public void Conflicts_follow_the_answer(ConflictChoice answer, string expected, string? extraFile)
    {
        using var temp = new TempDirectory();
        string source = temp.File(@"src\a.txt", "new"), target = temp.File(@"dst\a.txt", "old");
        File.SetAttributes(target, FileAttributes.ReadOnly);
        var prompts = new FakePrompts { ConflictAnswer = answer, NewName = "other.txt" };
        Run.Ok(Transfer(prompts, false, (source, target)));
        Assert.Equal(1, prompts.Conflicts);
        Assert.Equal(expected, File.ReadAllText(target));
        if (extraFile is not null) Assert.Equal("new", File.ReadAllText(temp[@"dst\" + extraFile]));
    }

    [Fact]
    public void Overwrite_older_compares_dates()
    {
        using var temp = new TempDirectory();
        temp.File(@"src\1.txt", "new"); temp.File(@"src\2.txt", "new");
        temp.File(@"dst\1.txt", "old"); temp.File(@"dst\2.txt", "old");
        File.SetLastWriteTimeUtc(temp[@"dst\1.txt"], DateTime.UtcNow.AddDays(-1));
        File.SetLastWriteTimeUtc(temp[@"dst\2.txt"], DateTime.UtcNow.AddDays(1));
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.OverwriteOlder };
        Run.Ok(Transfer(prompts, false, (temp["src"], temp["dst"])));
        Assert.Equal(("new", "old"), (File.ReadAllText(temp[@"dst\1.txt"]), File.ReadAllText(temp[@"dst\2.txt"])));
        Assert.Equal(1, prompts.Conflicts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Overwrite_other_size_leaves_files_of_the_same_size(bool move)
    {
        using var temp = new TempDirectory();
        foreach (string name in new[] { "same.txt", "longer.txt", "shorter.txt" }) temp.File(@"src\" + name, "new");
        temp.File(@"dst\same.txt", "old"); temp.File(@"dst\longer.txt", "older"); temp.File(@"dst\shorter.txt", "o");
        foreach (string file in Directory.GetFiles(temp["dst"])) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(1)); // dates do not matter
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.OverwriteOtherSize };
        Run.Ok(Transfer(prompts, move, (temp["src"], temp["dst"])));
        Assert.Equal(("old", "new", "new"), (File.ReadAllText(temp[@"dst\same.txt"]), File.ReadAllText(temp[@"dst\longer.txt"]), File.ReadAllText(temp[@"dst\shorter.txt"])));
        Assert.Equal(1, prompts.Conflicts);
        Assert.Equal(move ? ["same.txt"] : ["longer.txt", "same.txt", "shorter.txt"], Directory.GetFiles(temp["src"]).Select(f => Path.GetFileName(f)!).Order());

        // Not meant for what the same operation has just put there, whatever its size.
        TransferItem[] items = [new(temp.File(@"a\x.txt", "first"), temp[@"to\x.txt"]), new(temp.File(@"b\x.txt", "2"), temp[@"to\x.txt"])];
        prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Skip };
        Run.Ok(new TransferOperation(items, move) { Prompts = prompts, Policy = ConflictChoice.OverwriteOtherSize });
        Assert.Equal(("first", 1), (File.ReadAllText(temp[@"to\x.txt"]), prompts.Conflicts));
    }

    /// <summary>"Overwrite all" is meant for what was there before, not for what the same operation has just put there.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Files_of_the_same_name_do_not_replace_each_other(bool move, bool otherVolume)
    {
        using var temp = new TempDirectory();
        var items = new List<TransferItem>();
        temp.File(@"to\cover.jpg", "old");
        if ((otherVolume ? temp.Network("to") : temp["to"]) is not { } target) return;
        foreach (string name in new[] { "first", "second", "third" }) items.Add(new TransferItem(temp.File(name + @"\cover.jpg", name), target + @"\cover.jpg"));
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.RenameAll };
        Run.Ok(new TransferOperation(items, move) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll });
        Assert.Equal(["first", "second", "third"], Directory.GetFiles(temp["to"]).Select(File.ReadAllText).Order());
        Assert.StartsWith("This operation itself", Assert.Single(prompts.Notes)); // one answer for all of them
        if (move) Assert.DoesNotContain(items, i => File.Exists(i.Source));
    }

    [Fact]
    public void Files_in_directories_of_the_same_name_do_not_replace_each_other()
    {
        using var temp = new TempDirectory();
        temp.File(@"a\photos\1.jpg", "a"); temp.File(@"b\photos\1.jpg", "b"); temp.File(@"b\photos\2.jpg", "2");
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Skip };
        Run.Ok(new TransferOperation([new TransferItem(temp[@"a\photos"], temp[@"to\photos"]), new TransferItem(temp[@"b\photos"], temp[@"to\photos"])], true) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll });
        Assert.Equal((1, "a", "b", true), (prompts.Conflicts, File.ReadAllText(temp[@"to\photos\1.jpg"]), File.ReadAllText(temp[@"b\photos\1.jpg"]), File.Exists(temp[@"to\photos\2.jpg"])));

        // As in Linux.
        if (temp.CaseSensitive("linux") is null) return;
        temp.File(@"linux\readme", "small"); temp.File(@"linux\README", "large");
        Run.Ok(new TransferOperation([new TransferItem(temp["linux"], temp["windows"])], false) { Prompts = new FakePrompts { ConflictAnswer = ConflictChoice.RenameAll }, Policy = ConflictChoice.OverwriteAll });
        Assert.Equal(["large", "small"], Directory.GetFiles(temp["windows"]).Select(File.ReadAllText).Order());
    }

    [Fact]
    public void The_old_file_stays_when_the_new_one_cannot_be_read_to_the_end()
    {
        using var temp = new TempDirectory();
        string source = temp[@"from\film.bin"], target = temp.File(@"to\film.bin", "the old one");
        temp.Dir("from");
        File.WriteAllBytes(source, new byte[8 << 20]);
        TransferOperation Copy() => new([new TransferItem(source, target)], false) { Prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip }, Policy = ConflictChoice.OverwriteAll };
        using (var program = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            program.Lock(6 << 20, 100);
            Assert.Equal(1, Run.Ok(Copy()).Skipped);
        }
        Assert.Equal("the old one", File.ReadAllText(target));
        Assert.Equal([target], Directory.GetFiles(temp["to"]));

        Run.Ok(Copy());
        Assert.Equal(8 << 20, new FileInfo(target).Length);
        Assert.Equal([target], Directory.GetFiles(temp["to"]));
    }

    [Fact]
    public void An_overwritten_file_keeps_its_rights_and_what_is_open_can_still_be_written_to()
    {
        using var temp = new TempDirectory();
        string source = temp.File(@"from\a.txt", "new"), target = temp.File(@"to\a.txt", "old");
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        FileSecurity rights = new FileInfo(target).GetAccessControl();
        rights.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.ReadData, AccessControlType.Allow));
        new FileInfo(target).SetAccessControl(rights);
        File.SetAttributes(target, FileAttributes.ReadOnly | FileAttributes.Hidden);
        TransferOperation Copy() => new([new TransferItem(source, target)], false) { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll };
        Run.Ok(Copy());
        Assert.Equal("new", File.ReadAllText(target));
        var own = new FileInfo(target).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        Assert.Equal(everyone, Assert.Single(own).IdentityReference);

        // A program that has the file open and lets others write, but not replace it.
        File.WriteAllText(source, "newer");
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) Run.Ok(Copy());
        Assert.Equal("newer", File.ReadAllText(target));
        Assert.Equal([target], Directory.GetFiles(temp["to"]));

        // Not every drive takes them over. Then the old file itself gets the new contents, and keeps them.
        foreach (long large in new[] { 0, 1000 })
        {
            File.WriteAllText(source, "newest " + large);
            Run.Ok(new TransferOperation([new TransferItem(source, target)], false) { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll, LargeFile = large, SetRights = (_, _) => throw new InvalidOperationException("Method failed") });
            Assert.Equal("newest " + large, File.ReadAllText(target));
        }
        Assert.Equal([target], Directory.GetFiles(temp["to"]));
        Assert.Single(new FileInfo(target).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)));
    }

    /// <summary>The administrative share is another path to the same files, and nothing tells that they are the same.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1000)]
    [InlineData(true, 1000)]
    public void Nothing_is_lost_when_files_are_put_onto_themselves_by_another_path(bool move, long large)
    {
        using var temp = new TempDirectory();
        string[] files = [temp.File(@"d\a.txt", "only copy"), temp.File(@"d\sub\b.txt", "only copy"), temp.File(@"d\sub\none.txt", "")];
        temp.Dir(@"d\empty\e");
        if (temp.Network("d") is not { } there) return;
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        var items = new[] { "a.txt", "sub", "empty" }.Select(n => new TransferItem(temp[@"d\" + n], there + "\\" + n)).ToList();
        Run.Ok(new TransferOperation(items, move) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll, LargeFile = large, Copied = path => Assert.Fail(path) });
        Assert.Equal(files, Directory.GetFiles(temp["d"], "*", SearchOption.AllDirectories).Order());
        Assert.Equal(["only copy", "only copy", ""], files.Select(File.ReadAllText));
        Assert.True(Directory.Exists(temp[@"d\empty\e"]));
        // For each file, and for "e". Nothing was tried with them: whether Windows refuses to delete a file that is open depends on the way to it.
        Assert.Equal(move ? 4 : 3, prompts.Errors.Count);
        Assert.All(prompts.Errors, e => Assert.StartsWith("Source and target are the same", e));
    }

    [Fact]
    public void A_place_that_a_link_leads_to_is_recognized()
    {
        using var temp = new TempDirectory();
        string file = temp.File(@"real\a.txt", "only copy");
        temp.Junction("link", temp["real"]);
        TransferOperation Failed(string source, string target, bool move)
        {
            var operation = new TransferOperation([new TransferItem(source, target)], move) { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll };
            operation.Run();
            Assert.Equal(OperationState.Failed, operation.State);
            return operation;
        }
        Assert.StartsWith("Source and target are the same", Failed(temp[@"link\a.txt"], file, true).Error!.Message);
        Assert.StartsWith("Source and target are the same", Failed(file, temp[@"link\a.txt"], false).Error!.Message);
        // Copied into itself, a directory would never end.
        Assert.Contains("into itself", Failed(temp["real"], temp[@"link\new\real"], false).Error!.Message);
        Assert.Equal([file], Directory.GetFileSystemEntries(temp["real"]));
        Assert.Equal("only copy", File.ReadAllText(file));

        // The link itself can be moved to where it leads.
        Run.Ok(new TransferOperation([new TransferItem(temp["link"], temp[@"real\link"])], true) { Prompts = new FakePrompts() });
        Directory.Delete(temp[@"real\link"]);
    }

    [Fact]
    public void Nothing_is_left_where_files_can_be_changed_but_not_deleted()
    {
        using var temp = new TempDirectory();
        string source = temp.File(@"from\a.txt", "new"), target = temp.File(@"to\a.txt", "old");
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny);
        var directory = new DirectoryInfo(temp["to"]);
        void Change(Action<DirectorySecurity> change) { DirectorySecurity rights = directory.GetAccessControl(AccessControlSections.Access); change(rights); directory.SetAccessControl(rights); }
        Change(r => r.AddAccessRule(rule));
        try
        {
            var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Overwrite };
            Run.Ok(new TransferOperation([new TransferItem(source, target)], false) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll });
            Assert.Contains("its directory does not allow", Assert.Single(prompts.Notes));
            Assert.Equal("new", File.ReadAllText(target));
            Assert.Equal([target], Directory.GetFiles(temp["to"]));
        }
        finally { Change(r => r.RemoveAccessRuleSpecific(rule)); }

        // The same for a single file, whose rights the new one would get.
        var here = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
        var single = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.Delete, AccessControlType.Deny);
        FileSecurity own = new FileInfo(target).GetAccessControl(AccessControlSections.Access);
        own.AddAccessRule(single);
        new FileInfo(target).SetAccessControl(own);
        Change(r => r.AddAccessRule(here));
        try
        {
            File.WriteAllText(source, "newer");
            Run.Ok(new TransferOperation([new TransferItem(source, target)], false) { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll });
            Assert.Equal("newer", File.ReadAllText(target));
            Assert.Equal([target], Directory.GetFiles(temp["to"]));
        }
        finally { Change(r => r.RemoveAccessRuleSpecific(here)); }
    }

    /// <summary>Such a file can only be written into, and is lost when that fails. Large files take long, so it has to be clear before, and nothing is copied twice.</summary>
    [Theory]
    [InlineData(FileShare.ReadWrite, false)]
    [InlineData(FileShare.ReadWrite | FileShare.Delete, false)] // as the viewer opens files
    [InlineData(FileShare.ReadWrite | FileShare.Delete, true)]
    public void Large_files_in_use_are_only_overwritten_after_a_question(FileShare share, bool network)
    {
        using var temp = new TempDirectory();
        string[] sources = [temp.File(@"from\a.txt", "new"), temp.File(@"from\b.txt", "new"), temp.File(@"from\c.txt", "new")], targets = [temp.File(@"to\a.txt", "old"), temp.File(@"to\b.txt", "old"), temp.File(@"to\c.txt", "old")];
        if ((network ? temp.Network("to") : temp["to"]) is not { } to) return;
        var written = new List<string>();
        FakePrompts Copy(ConflictChoice answer)
        {
            var prompts = new FakePrompts { ConflictAnswer = answer };
            Run.Ok(new TransferOperation([.. sources.Select(s => new TransferItem(s, PathUtil.Combine(to, PathUtil.FileName(s))))], false) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll, LargeFile = 0, Copied = written.Add });
            Assert.Contains("it is open in a program", Assert.Single(prompts.Notes)); // one answer for both of them, and none for "c"
            return prompts;
        }
        using (new FileStream(targets[0], FileMode.Open, FileAccess.Read, share))
        using (new FileStream(targets[1], FileMode.Open, FileAccess.Read, share))
        {
            Copy(ConflictChoice.SkipAll);
            Assert.Equal(["old", "old", "new"], targets.Select(Shared));
            Assert.EndsWith(".~tmp", Assert.Single(written));
            written.Clear();
            Copy(ConflictChoice.OverwriteAll);
            Assert.Equal(["new", "new", "new"], targets.Select(Shared));
            Assert.Equal([PathUtil.Combine(to, "a.txt"), PathUtil.Combine(to, "b.txt")], written.Take(2));
            Assert.Equal(3, written.Count);
        }
        Assert.Equal(targets, Directory.GetFiles(temp["to"]).Order());

        static string Shared(string path)
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd();
        }
    }

    /// <summary>Another program opens the old file while the new one is copied beside it. Then the finished copy is all that is left when writing into the old one ends early.</summary>
    [Theory]
    [InlineData("cancelled before")]
    [InlineData("cancel")]
    [InlineData("skip")]
    [InlineData("retry")]
    [InlineData("source gone")]
    public void A_finished_copy_stays_until_its_contents_have_arrived(string kind)
    {
        using var temp = new TempDirectory();
        string text = new('n', 300_000), old = new('o', 300_000), source = temp.File(@"from\a.txt", text), target = temp.File(@"to\a.txt", old), finished = "";
        FileStream? program = null, writer = null;
        TransferOperation operation = null!;
        int copies = 0;
        operation = new TransferOperation([new TransferItem(source, target)], false)
        {
            Prompts = new FakePrompts { ErrorAnswer = kind == "retry" ? ErrorChoice.Retry : kind == "cancel" ? ErrorChoice.Cancel : ErrorChoice.Skip },
            Policy = ConflictChoice.OverwriteAll,
            Copied = path =>
            {
                if (copies++ > 0) { if (copies == 2) program!.Dispose(); return; }
                finished = path;
                program = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                if (kind == "cancelled before") operation.Cancel();
                else if (kind == "source gone") writer = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                else program.Lock(200_000, 1000);
            },
        };
        try { operation.Run(); }
        finally { program?.Dispose(); writer?.Dispose(); }
        if (kind is "retry" or "source gone" or "cancelled before")
        {
            Assert.Equal(kind == "cancelled before" ? (OperationState.Cancelled, old) : (OperationState.Completed, text), (operation.State, File.ReadAllText(target)));
            Assert.Equal([target], Directory.GetFiles(temp["to"]));
            return;
        }
        Assert.Equal(OperationState.Failed, operation.State);
        Assert.Contains($"{target}\n{finished}", operation.Error!.Message);
        Assert.NotEqual(text, File.ReadAllText(target));
        Assert.Equal(text, File.ReadAllText(finished));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1 << 20)]
    public void Errors_while_reading_do_no_harm_to_a_compressed_file(long large)
    {
        using var temp = new TempDirectory();
        string old = new('o', 300_000), source = temp.File(@"from\a.txt", new string('n', 300_000)), target = temp.File(@"to\a.txt", old);
        if (!Compress(target)) return;
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        using (var program = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            program.Lock(200_000, 1000);
            Run.Ok(new TransferOperation([new TransferItem(source, target)], false) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll, LargeFile = large });
        }
        Assert.Equal((1, 0, old), (prompts.Errors.Count, prompts.Conflicts, File.ReadAllText(target)));
        Assert.Equal([target], Directory.GetFiles(temp["to"]));
    }

    /// <summary>True when the drive can do that.</summary>
    private static bool Compress(string file)
    {
        using var process = Process.Start(new ProcessStartInfo("compact.exe", ["/c", file]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return File.GetAttributes(file).HasFlag(FileAttributes.Compressed);
    }

    /// <summary>Links can be made up. Whoever copies one must not connect to the computer that it names.</summary>
    [Fact]
    public void Copying_asks_no_computer_that_only_a_link_names()
    {
        using var temp = new TempDirectory();
        string file = temp.File(@"real\a.txt", "a");
        var time = Stopwatch.StartNew();
        FileItem away = ChecksumTests.AsLink(temp.MadeUpJunction("away", @"\??\UNC\192.0.2.1\share")), near = ChecksumTests.AsLink(temp.Junction("near", temp["real"]));
        Assert.False(TransferOperation.LeadsTo(away, NativeFind.Get(file)!));
        Assert.False(TransferOperation.LeadsTo(near, NativeFind.Get(file)!));
        Assert.True(TransferOperation.LeadsTo(near, NativeFind.Get(temp["real"])!)); // it would replace the only thing it leads to
        // An empty directory that is moved onto such a link has nothing to put there.
        temp.Dir(@"from\away");
        Run.Ok(new TransferOperation([new TransferItem(temp[@"from\away"], temp["away"])], true) { Prompts = new FakePrompts() });
        Assert.False(Directory.Exists(temp[@"from\away"]));
        Assert.True(time.ElapsedMilliseconds < 2000, time.Elapsed.ToString());

        // This needs a privilege.
        try { foreach (string directory in new[] { "x", "y" }) { temp.Dir(directory); File.CreateSymbolicLink(temp[directory + @"\link.txt"], file); } } catch (IOException) { return; }
        Run.Ok(new TransferOperation([new TransferItem(temp[@"x\link.txt"], temp[@"y\link.txt"])], true) { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll });
        Assert.Equal((file, "a", false), (new FileInfo(temp[@"y\link.txt"]).LinkTarget, File.ReadAllText(file), File.Exists(temp[@"x\link.txt"])));
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        Run.Ok(new TransferOperation([new TransferItem(temp[@"y\link.txt"], file)], false) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll });
        Assert.StartsWith("The link leads to the file", Assert.Single(prompts.Errors));
        Assert.Equal("a", File.ReadAllText(file));
    }

    [Fact]
    public void Nothing_happens_to_the_old_file_when_the_source_cannot_be_opened()
    {
        using var temp = new TempDirectory();
        string source = temp.File(@"from\a.txt", "new"), target = temp.File(@"to\a.txt", "newer");
        File.SetAttributes(target, FileAttributes.ReadOnly);
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        using (new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(1, Run.Ok(new TransferOperation([new TransferItem(source, target)], false) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll }).Skipped);
        Assert.Equal((FileAttributes.ReadOnly, "newer"), (File.GetAttributes(target), File.ReadAllText(target)));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1 << 20)]
    [InlineData(true, 1 << 20)]
    public void An_overwritten_file_keeps_its_date_of_creation_and_stays_compressed(bool compressed, long large)
    {
        using var temp = new TempDirectory();
        string source = temp.File(@"from\a.txt", new string('n', 100_000)), target = temp.File(@"to\a.txt", new string('o', 100_000));
        if (compressed && !Compress(target)) return;
        var made = new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetCreationTimeUtc(target, made);
        string written = "";
        Run.Ok(new TransferOperation([new TransferItem(source, target)], false) { Prompts = new FakePrompts(), Policy = ConflictChoice.OverwriteAll, LargeFile = large, Copied = path => written = path });
        Assert.Equal((made, compressed, File.GetLastWriteTimeUtc(source)), (File.GetCreationTimeUtc(target), File.GetAttributes(target).HasFlag(FileAttributes.Compressed), File.GetLastWriteTimeUtc(target)));
        Assert.Equal(File.ReadAllText(source), File.ReadAllText(target));
        Assert.EndsWith(".~tmp", written);
        Assert.Equal([target], Directory.GetFiles(temp["to"]));
    }

    /// <summary>What another program writes to a file while it is copied is not in the copy, so the original has to stay.</summary>
    [Fact]
    public void A_file_that_changes_while_it_is_moved_is_not_deleted()
    {
        using var temp = new TempDirectory();
        string source = temp.File(@"from\log.txt", "first");
        temp.Dir("to");
        if (temp.Network("to") is not { } target) return;
        int writes = 0;
        TransferOperation Move(FakePrompts prompts) => new([new TransferItem(source, target + @"\log.txt")], true)
            { Prompts = prompts, Policy = ConflictChoice.OverwriteAll, Copied = _ => { if (writes++ == 0) File.AppendAllText(source, " and late"); } };
        var skip = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        Run.Ok(Move(skip));
        Assert.StartsWith("Another program has written to the file", Assert.Single(skip.Errors));
        Assert.Equal("first and late", File.ReadAllText(source));

        // Trying again copies the new contents.
        writes = 0;
        var again = new FakePrompts { ErrorAnswer = ErrorChoice.Retry };
        Run.Ok(Move(again));
        Assert.Equal((1, false, "first and late and late"), (again.Errors.Count, File.Exists(source), File.ReadAllText(temp[@"to\log.txt"])));
    }

    [Fact]
    public void Cancelled_conflict_changes_nothing()
    {
        using var temp = new TempDirectory();
        string source = temp.File(@"src\a.txt", "new"), target = temp.File(@"dst\a.txt", "old");
        var operation = Transfer(new FakePrompts(), true, (source, target));
        operation.Run();
        Assert.Equal(OperationState.Cancelled, operation.State);
        Assert.Equal(("new", "old"), (File.ReadAllText(source), File.ReadAllText(target)));
    }

    [Fact]
    public void Move_merges_into_an_existing_directory_and_keeps_skipped_files()
    {
        using var temp = new TempDirectory();
        temp.File(@"src\same.txt", "new"); temp.File(@"src\sub\only.txt", "1");
        temp.File(@"dst\same.txt", "old");
        Run.Ok(Transfer(new FakePrompts { ConflictAnswer = ConflictChoice.Skip }, true, (temp["src"], temp["dst"])));
        Assert.Equal("old", File.ReadAllText(temp[@"dst\same.txt"]));
        Assert.True(File.Exists(temp[@"dst\sub\only.txt"]));
        Assert.True(File.Exists(temp[@"src\same.txt"]), "a skipped file must not be lost");
        Assert.False(Directory.Exists(temp[@"src\sub"]));
    }

    [Fact]
    public void Directory_cannot_go_into_itself()
    {
        using var temp = new TempDirectory();
        temp.File(@"a\x.txt");
        foreach (bool move in new[] { false, true })
        {
            var operation = Transfer(new FakePrompts(), move, (temp["a"], temp[@"a\b\a"]));
            operation.Run();
            Assert.Equal(OperationState.Failed, operation.State);
        }
        Assert.True(File.Exists(temp[@"a\x.txt"]));
        Assert.False(Directory.Exists(temp[@"a\b"]));
    }

    [Fact]
    public void Changing_only_the_case_of_a_name_works()
    {
        using var temp = new TempDirectory();
        temp.File("readme.txt");
        Run.Ok(Transfer(new FakePrompts(), true, (temp["readme.txt"], temp["README.txt"])));
        Assert.Equal("README.txt", Path.GetFileName(Directory.GetFiles(temp.Path).Single()));
    }

    [Fact]
    public void Deleting_a_junction_leaves_its_target_alone()
    {
        using var temp = new TempDirectory();
        string precious = temp.File(@"real\precious.txt");
        temp.File(@"victim\x.txt");
        temp.Junction(@"victim\link", temp["real"]);
        Run.Ok(new DeleteOperation([temp["victim"]], DeleteMode.Permanent) { Prompts = new FakePrompts() });
        Assert.False(Directory.Exists(temp["victim"]));
        Assert.True(File.Exists(precious));
    }

    [Fact]
    public void Write_protected_links_can_be_deleted()
    {
        using var temp = new TempDirectory();
        string precious = temp.File(@"real\precious.txt");
        void Protect(string path) => File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        temp.File(@"victim\x.txt");
        Protect(temp.Junction(@"victim\link", temp["real"]));
        Run.Ok(new DeleteOperation([temp["victim"]], DeleteMode.Permanent) { Prompts = new FakePrompts() });
        Assert.False(Directory.Exists(temp["victim"]));
        Assert.True(File.Exists(precious));

        // After a move to another volume, which this computer may not have.
        Protect(temp.Junction("moved", temp["real"]));
        TransferOperation.DeleteSource(NativeFind.Get(temp["moved"])!);
        Assert.False(Directory.Exists(temp["moved"]));
        Assert.True(File.Exists(precious));
    }

    [Fact]
    public void Times_after_the_year_9999_are_shown_and_copied()
    {
        using var temp = new TempDirectory();
        string far = temp.File(@"src\year 19860.txt"), farthest = temp.File(@"src\year 30828.txt");
        FileTimes.Set(far, FileTimes.Year19860);
        FileTimes.Set(farthest, 0x7FFF_0000_0000_0000L);
        FileTimes.Set(temp["src"], FileTimes.Year19860);

        foreach (FileItem item in new[] { far, farthest, temp["src"] }.Select(p => NativeFind.Get(p)!))
        {
            Assert.Equal(DateTime.MaxValue.Ticks, item.ModifiedUtcTicks);
            Assert.Equal(9999, item.Modified.Year);
            Assert.StartsWith("31.12.9999", new AlesteCommander.Core.Settings.BehaviorSettings().DateText(item));
        }
        Run.Ok(Transfer(new FakePrompts(), false, (temp["src"], temp["dst"])));
        Assert.True(File.Exists(temp[@"dst\year 19860.txt"]) && File.Exists(temp[@"dst\year 30828.txt"]));

        // Entries without a time of their own have that of the archive.
        using (var packed = new GZipStream(File.Create(temp["notes.txt.gz"]), CompressionLevel.Fastest)) packed.Write("notes"u8);
        FileTimes.Set(temp["notes.txt.gz"], FileTimes.Year19860);
        Assert.Equal(["notes.txt"], ArchiveCatalog.Get(temp["notes.txt.gz"]).Select(e => e.Path));
        Run.Ok(new ExtractOperation(temp["notes.txt.gz"], null, "", temp["x"]) { Prompts = new FakePrompts() });
        Assert.Equal("notes", File.ReadAllText(temp[@"x\notes.txt"]));
    }

    [Fact]
    public void Junctions_are_copied_as_junctions_without_special_rights()
    {
        using var temp = new TempDirectory();
        temp.File(@"real\one.txt", "one");
        temp.File(@"src\a.txt");
        temp.Junction(@"src\link", temp["real"]);
        try
        {
            Run.Ok(Transfer(new FakePrompts(), false, (temp["src"], temp["dst"])));
            FileItem copy = NativeFind.Get(temp[@"dst\link"])!;
            Assert.Equal((true, FileItem.TagMountPoint), (copy.IsLink, copy.ReparseTag));
            Assert.Equal(new DirectoryInfo(temp[@"src\link"]).LinkTarget, new DirectoryInfo(temp[@"dst\link"]).LinkTarget);
            Assert.Equal("one", File.ReadAllText(temp[@"dst\link\one.txt"]));
        }
        finally
        {
            if (Directory.Exists(temp[@"dst\link"])) Directory.Delete(temp[@"dst\link"]);
        }
    }

    [Fact]
    public void Write_protected_files_need_a_confirmation()
    {
        using var temp = new TempDirectory();
        string path = temp.File(@"d\p.txt");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var refuse = new FakePrompts { ProtectedAnswer = ProtectedChoice.Skip };
        Run.Ok(new DeleteOperation([temp["d"]], DeleteMode.Permanent) { Prompts = refuse });
        Assert.True(File.Exists(path));
        Run.Ok(new DeleteOperation([temp["d"]], DeleteMode.Permanent) { Prompts = new FakePrompts { ProtectedAnswer = ProtectedChoice.Yes } });
        Assert.False(Directory.Exists(temp["d"]));
        Assert.Equal(1, refuse.Protected);
    }

    [Fact]
    public void Wipe_removes_files()
    {
        using var temp = new TempDirectory();
        temp.File(@"w\secret.txt", new string('s', 5000));
        Run.Ok(new DeleteOperation([temp["w"]], DeleteMode.Wipe) { Prompts = new FakePrompts() });
        Assert.False(Directory.Exists(temp["w"]));
    }

    [Fact]
    public void Locked_files_are_reported_and_skipped()
    {
        using var temp = new TempDirectory();
        string locked = temp.File(@"d\locked.txt");
        temp.File(@"d\free.txt");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
            var operation = Run.Ok(new DeleteOperation([temp["d"]], DeleteMode.Permanent) { Prompts = prompts });
            Assert.Single(prompts.Errors);
            Assert.Equal(1, operation.Skipped);
        }
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(temp[@"d\free.txt"]));
    }

    [Fact]
    public void A_file_that_cannot_be_recycled_holds_back_only_itself()
    {
        using var temp = new TempDirectory();
        string[] files = [.. Enumerable.Range(0, 45).Select(i => temp.File($"{i}.txt"))];
        // Stands in for the shell, which stops at a file in use and leaves the rest of the batch.
        void Recycler(string[] batch)
        {
            foreach (string path in batch)
            {
                if (path == files[2]) throw new IOException("In use: " + path);
                File.Delete(path);
            }
        }
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        var operation = Run.Ok(new DeleteOperation(files, DeleteMode.RecycleBin) { Prompts = prompts, Recycler = Recycler });
        Assert.Equal([files[2]], Directory.GetFiles(temp.Path));
        Assert.Equal((1, 1, 45), (prompts.Errors.Count, operation.Skipped, operation.FilesDone));
        Assert.Contains(files[2], prompts.Errors[0]);
    }

    [Theory]
    [InlineData("photo.jpg", "*.bak", "photo.bak")]
    [InlineData("photo.jpg", "*_old.*", "photo_old.jpg")]
    [InlineData("photo.jpg", "new.*", "new.jpg")]
    [InlineData("readme", "*.txt", "readme.txt")]
    public void Copy_masks_rename(string name, string mask, string expected) => Assert.Equal(expected, TargetPath.ApplyMask(name, mask));

    [Fact]
    public void Target_text_is_a_directory_or_a_new_name()
    {
        using var temp = new TempDirectory();
        string file = temp.File("a.txt");
        temp.Dir("existing");
        string Target(string text) => TargetPath.Resolve([file], text, temp.Path).Single().Target;
        Assert.Equal(temp[@"existing\a.txt"], Target("existing"));
        Assert.Equal(temp[@"new\a.txt"], Target(@"new\"));
        Assert.Equal(temp["b.txt"], Target("b.txt"));
        Assert.Equal(temp[@"existing\a.txt"], Target(temp[@"existing\*.*"]));
        Assert.Equal(temp[@"new\a.txt"], TargetPath.Resolve([file, temp["existing"]], "new", temp.Path)[0].Target);
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("7z")]
    [InlineData("tar.gz")]
    [InlineData("tar.xz")]
    [InlineData("tar.zst")]
    [InlineData("tar")]
    public void Archives_round_trip_with_unicode_names(string format)
    {
        using var temp = new TempDirectory();
        temp.File(@"src\grüße – привет.txt", "hällo");
        temp.File(@"src\sub\data.bin", new string('z', 300_000));
        temp.Dir(@"src\empty");
        string archive = temp["out." + format];
        Run.Ok(new PackOperation([temp["src"]], archive, format, CompressionLevel.Optimal) { Prompts = new FakePrompts() });

        Listing root = ListingService.List(archive);
        Assert.Equal(LocationKind.Archive, root.Kind);
        Assert.Equal(["src"], root.Items.Where(i => !i.IsParent).Select(i => i.Name));
        Listing inner = ListingService.List(archive + @"\src");
        Assert.Equal(["empty", "grüße – привет.txt", "sub"], inner.Items.Where(i => !i.IsParent).Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal(archive, inner.Items.Single(i => i.IsParent).FullPath);

        Run.Ok(new ExtractOperation(archive, [@"src\grüße – привет.txt", @"src\sub"], "src", temp["x"]) { Prompts = new FakePrompts() });
        Assert.Equal("hällo", File.ReadAllText(temp[@"x\grüße – привет.txt"]));
        Assert.Equal(300_000, new FileInfo(temp[@"x\sub\data.bin"]).Length);
        Assert.False(Directory.Exists(temp[@"x\empty"]));
        Run.Ok(new ExtractOperation(archive, null, "", null) { Prompts = new FakePrompts() });
    }

    [Fact]
    public void Zip_files_can_be_extended_and_reduced()
    {
        using var temp = new TempDirectory();
        string archive = temp["a.zip"];
        Run.Ok(new PackOperation([temp.File("1.txt", "one")], archive, "zip", CompressionLevel.Fastest) { Prompts = new FakePrompts() });
        Run.Ok(new PackOperation([temp.File("2.txt", "two")], archive, "zip", CompressionLevel.Fastest, "docs") { Prompts = new FakePrompts() });
        Assert.Equal(["1.txt", @"docs\2.txt"], ArchiveCatalog.Get(archive).Select(e => e.Path));
        Run.Ok(new ZipDeleteOperation(archive, ["docs"]) { Prompts = new FakePrompts() });
        Assert.Equal(["1.txt"], ArchiveCatalog.Get(archive).Select(e => e.Path));
    }

    [Fact]
    public void Programs_started_meanwhile_do_not_lock_archives()
    {
        using var temp = new TempDirectory();
        string packed = temp["a.7z"], source = temp.File("a.txt", "text");
        var children = new List<Process>();
        // Waits for input, so it lives until the end of the test. Redirected streams make Windows hand over all inheritable files.
        void StartProgram() => children.Add(Process.Start(new ProcessStartInfo("cmd.exe", "/c set /p x=") { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true })!);
        try
        {
            using (var writer = new LibArchive.Writer(packed, "7z"))
            {
                StartProgram();
                using Stream content = File.OpenRead(source);
                writer.Add("a.txt", false, DateTime.UtcNow, content, null);
                writer.Finish();
            }
            File.Move(packed, temp["b.7z"]);
            LibArchive.Read(temp["b.7z"], null, default, (_, _) => StartProgram());
            Assert.Equal([false, false], children.Select(c => c.HasExited));
            File.Delete(temp["b.7z"]);
        }
        finally
        {
            foreach (Process child in children)
            {
                child.StandardInput.Close();
                child.WaitForExit(5000);
                child.Dispose();
            }
        }
    }

    [Fact]
    public void Zip_files_are_deleted_only_after_complete_extraction()
    {
        using var temp = new TempDirectory();
        string good = temp["good.zip"], damaged = temp["damaged.zip"];
        using (ZipArchive zip = ZipFile.Open(good, ZipArchiveMode.Create))
            foreach (var (name, attributes) in new[] { ("a.txt", 0), ("deep/hidden.txt", 2), ("locked.txt", 1) })
            {
                ZipArchiveEntry entry = zip.CreateEntry(name);
                entry.ExternalAttributes = attributes;
                using var writer = new StreamWriter(entry.Open());
                writer.Write(name);
            }
        using (ZipArchive zip = ZipFile.Open(damaged, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("t.txt", CompressionLevel.NoCompression).Open());
            writer.Write(new string('a', 5000));
        }
        byte[] bytes = File.ReadAllBytes(damaged);
        bytes[1000] ^= 1;
        File.WriteAllBytes(damaged, bytes);
        temp.File(@"good\a.txt", "old");

        Run.Ok(new ExtractOperation(good, null, "", temp["good"]) { Prompts = new FakePrompts(), OverwriteAll = true, DeleteArchive = true });
        Assert.False(File.Exists(good));
        Assert.Equal("a.txt", File.ReadAllText(temp[@"good\a.txt"]));
        Assert.True(File.GetAttributes(temp[@"good\deep\hidden.txt"]).HasFlag(FileAttributes.Hidden));
        Assert.True(File.GetAttributes(temp[@"good\locked.txt"]).HasFlag(FileAttributes.ReadOnly));
        File.SetAttributes(temp[@"good\locked.txt"], FileAttributes.Normal);

        // Neither when the damaged file is left out, nor when the user stops there.
        foreach (var (answer, state) in new[] { (ErrorChoice.Skip, OperationState.Completed), (ErrorChoice.Cancel, OperationState.Cancelled) })
        {
            var failing = new ExtractOperation(damaged, null, "", temp["damaged"]) { Prompts = new FakePrompts { ErrorAnswer = answer }, OverwriteAll = true, DeleteArchive = true };
            failing.Run();
            Assert.Equal(state, failing.State);
            Assert.True(File.Exists(damaged));
        }
    }

    [Fact]
    public void Archive_paths_cannot_escape_the_target()
    {
        using var temp = new TempDirectory();
        string archive = temp["evil.zip"];
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("../../evil.txt").Open())) writer.Write("x");
        var operation = new ExtractOperation(archive, null, "", temp[@"a\b"]) { Prompts = new FakePrompts() };
        operation.Run();
        Assert.Equal(OperationState.Failed, operation.State);
        Assert.False(File.Exists(temp["evil.txt"]));
    }

    [Theory]
    [InlineData("a/../../b", null)]
    [InlineData(@"c:\windows\x", @"c_\windows\x")]
    [InlineData("/etc/passwd", @"etc\passwd")]
    [InlineData("file.txt:stream", "file.txt_stream")]
    [InlineData("dir/NUL.txt", @"dir\_NUL.txt")]
    [InlineData("trailing. ", "trailing")]
    public void Archive_names_are_made_safe(string name, string? expected) => Assert.Equal(expected, LibArchive.SafeRelativePath(name));

    [Fact]
    public async Task Cancelling_a_copy_removes_the_partial_file()
    {
        using var temp = new TempDirectory();
        string source = temp["big.bin"];
        using (var stream = File.Create(source)) stream.SetLength(3L << 30); // sparse enough to create instantly
        var manager = new OperationManager();
        var operation = Transfer(new FakePrompts(), false, (source, temp["copy.bin"]));
        Task done = manager.Start(operation);
        while (operation.BytesDone == 0 && operation.IsActive) await Task.Delay(1);
        operation.Cancel();
        await done;
        Assert.Equal(OperationState.Cancelled, operation.State);
        Assert.False(File.Exists(temp["copy.bin"]));
        Assert.True(File.Exists(source));
    }

    /// <summary>Made with WinRAR, each holds secret.txt and has the password "pass1".</summary>
    private const string
        ProtectedZip = "UEsDBBQACQBjAOhNlF0AAAAAJAAAAAYAAAAKAAsAc2VjcmV0LnR4dAGZBwACAEFFAwgA2qFBwnckoTqxfJWxTgIK/8fTzOwBy2EpTZw3CY3UfnBo+9g5UEsHCAAAAAAkAAAABgAAAFBLAQIfABQACQBjAOhNlF0AAAAAJAAAAAYAAAAKAC8AAAAAAAAAIAAAAAAAAABzZWNyZXQudHh0CgAgAAAAAAABABgAqeN0802Q3QGp43TzTZDdAcm8dPNNkN0BAZkHAAIAQUUDCABQSwUGAAAAAAEAAQBnAAAAZwAAAAAA",
        ProtectedRar = "UmFyIRoHAQAzkrXlCgEFBgAFAQGAgAAQZzmmVwIDPKAABIYAIDxONdCAAwAKc2VjcmV0LnR4dDABAAMPSsX+sd8u/fmnPKc5vJCyDBsZxBzeVF0o+Lcjivh+WY35ocMCJ793hJy8uZYKAwKp43TzTZDdAQFmQE9skOmcmvdxjJ5iQL/+YOHf9B4zMHh2EOwWIg0oHXdWUQMFBAA=";

    [Fact]
    public void A_wrong_password_is_asked_for_again()
    {
        using var temp = new TempDirectory();
        File.WriteAllBytes(temp["a.zip"], Convert.FromBase64String(ProtectedZip));
        var prompts = new FakePrompts { Passwords = new(["wrong", "pass1"]) };
        Run.Ok(new ExtractOperation(temp["a.zip"], null, "", temp["x"]) { Prompts = prompts });
        Assert.Empty(prompts.Passwords);
        Assert.Equal("hello", File.ReadAllText(temp[@"x\secret.txt"]).Trim());
    }

    /// <summary>Puts the entries of two small zip files into one, without looking into them. The second one holds a single entry.</summary>
    private static byte[] Join(byte[] first, byte[] second)
    {
        static (byte[] Data, byte[] Directory) Split(byte[] zip)
        {
            int size = BitConverter.ToInt32(zip, zip.Length - 10), at = BitConverter.ToInt32(zip, zip.Length - 6);
            return (zip[..at], zip[at..(at + size)]);
        }
        var (a, b) = (Split(first), Split(second));
        BitConverter.GetBytes(a.Data.Length).CopyTo(b.Directory, 42); // where the entry begins now
        byte[] end = first[^22..];
        short count = (short)(BitConverter.ToInt16(end, 8) + 1);
        BitConverter.GetBytes(count).CopyTo(end, 8);
        BitConverter.GetBytes(count).CopyTo(end, 10);
        BitConverter.GetBytes(a.Directory.Length + b.Directory.Length).CopyTo(end, 12);
        BitConverter.GetBytes(a.Data.Length + b.Data.Length).CopyTo(end, 16);
        return [.. a.Data, .. b.Data, .. a.Directory, .. b.Directory, .. end];
    }

    [Fact]
    public void The_password_does_not_bring_back_earlier_questions()
    {
        using var temp = new TempDirectory();
        Run.Ok(new PackOperation([temp.File("open.txt", "everybody")], temp["open.zip"], "zip", CompressionLevel.Optimal) { Prompts = new FakePrompts() });
        File.WriteAllBytes(temp["both.zip"], Join(File.ReadAllBytes(temp["open.zip"]), Convert.FromBase64String(ProtectedZip)));
        temp.File(@"x\open.txt", "old");
        temp.File(@"x\secret.txt", "old");
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Overwrite, Passwords = new(["wrong", "pass1"]) };
        ExtractOperation operation = Run.Ok(new ExtractOperation(temp["both.zip"], null, "", temp["x"]) { Prompts = prompts });
        Assert.Empty(prompts.Passwords);
        Assert.Equal(2, prompts.Conflicts); // one for each file
        Assert.Equal(("everybody", "hello"), (File.ReadAllText(temp[@"x\open.txt"]), File.ReadAllText(temp[@"x\secret.txt"]).Trim()));
        Assert.Equal((2, operation.BytesTotal), (operation.FilesDone, operation.BytesDone));

        // Testing counts every file once as well.
        ExtractOperation check = Run.Ok(new ExtractOperation(temp["both.zip"], null, "", null) { Prompts = new FakePrompts { Passwords = new(["pass1"]) } });
        Assert.Equal((2, check.BytesTotal), (check.FilesDone, check.BytesDone));
    }

    private sealed class Endless : FileOperation
    {
        public override string Title => "Endless";
        protected override void Execute() { while (true) { Checkpoint(); Thread.Sleep(5); } }
    }

    [Fact]
    public async Task All_operations_pause_together()
    {
        var manager = new OperationManager();
        Endless first = new() { Prompts = new FakePrompts() }, second = new() { Prompts = new FakePrompts() };
        Task all = Task.WhenAll(manager.Start(first), manager.Start(second));
        while (first.State != OperationState.Running || second.State != OperationState.Running) await Task.Delay(5);
        first.TogglePause();
        manager.TogglePauseAll();
        Assert.Equal((OperationState.Paused, OperationState.Paused), (first.State, second.State));
        manager.TogglePauseAll();
        Assert.Equal((OperationState.Running, OperationState.Running), (first.State, second.State));
        first.Cancel();
        second.Cancel();
        await all;
    }

    [Fact]
    public void Nobody_is_asked_for_a_password_that_cannot_help()
    {
        using var temp = new TempDirectory();
        File.WriteAllBytes(temp["a.rar"], Convert.FromBase64String(ProtectedRar));
        var prompts = new FakePrompts { Passwords = new(["pass1"]) };
        var operation = new ExtractOperation(temp["a.rar"], null, "", temp["x"]) { Prompts = prompts };
        operation.Run();
        Assert.Equal(OperationState.Failed, operation.State);
        Assert.Contains("only ZIP", operation.Error!.Message);
        Assert.Single(prompts.Passwords);
        Assert.Empty(Directory.GetFiles(temp["x"]));
    }
}
