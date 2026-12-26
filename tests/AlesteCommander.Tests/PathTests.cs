using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Rename;
using AlesteCommander.Core.Scripting;
using AlesteCommander.Core.Search;
using AlesteCommander.Core.Settings;
using Microsoft.Win32.SafeHandles;

namespace AlesteCommander.Tests;

/// <summary>Cases in which the wrong file would be hit, or the right one be missed or damaged.</summary>
public class PathTests
{
    [Fact]
    public void A_name_with_a_dot_at_its_end_is_another_file()
    {
        using var temp = new TempDirectory();
        string important = temp.File(@"report\important.txt"), dotted = temp["report."];
        Directory.CreateDirectory(@"\\?\" + dotted);
        File.WriteAllText(@"\\?\" + dotted + @"\inner.txt", "inner");

        Assert.Equal(["inner.txt"], ListingService.List(dotted).Items.Where(i => !i.IsParent).Select(i => i.Name));
        Assert.False(DeleteOperation.HasRecycleBin(dotted)); // the recycle bin would take "report"
        Run.Ok(new TransferOperation([new TransferItem(dotted, temp["copy"])], false) { Prompts = new FakePrompts() });
        Assert.Equal("inner", File.ReadAllText(temp[@"copy\inner.txt"]));
        Run.Ok(new TransferOperation([new TransferItem(dotted + @"\inner.txt", temp["moved.txt"])], true) { Prompts = new FakePrompts() });
        Assert.Equal("inner", File.ReadAllText(temp["moved.txt"]));
        Run.Ok(new DeleteOperation([dotted], DeleteMode.Permanent) { Prompts = new FakePrompts() });
        Assert.Null(NativeFind.Get(dotted));
        Assert.True(File.Exists(important));
    }

    [Theory]
    [InlineData(@"\temp", @"D:\work", @"D:\temp")]
    [InlineData(@"\", @"D:\work", @"D:\")]
    [InlineData(@"..\x", @"D:\work\a", @"D:\work\x")]
    [InlineData("sub/deep/", @"D:\work", @"D:\work\sub\deep")]
    [InlineData("e:", @"D:\work", @"e:\")]
    [InlineData("d:docs", @"D:\work", @"D:\work\docs")]
    [InlineData(@"E:\a\.\b\..\c", @"D:\work", @"E:\a\c")]
    [InlineData(@"\temp", @"\\server\share\logs", @"\\server\share\temp")]
    [InlineData(@"\\other\share\x", @"D:\work", @"\\other\share\x")]
    [InlineData("report.", @"D:\work", @"D:\work\report.")]
    [InlineData(@"\??\UNC\other\share\x", @"D:\work", @"\\?\UNC\other\share\x")] // for Windows, these two are the same
    [InlineData("/??/C:/x", @"D:\work", @"\\?\C:\x")]
    public void Typed_paths_belong_to_the_directory_that_is_shown(string typed, string directory, string expected) => Assert.Equal(expected, PathUtil.Full(typed, directory));

    [Fact]
    public void Targets_stay_on_the_drive_of_the_panel()
    {
        Assert.Equal(@"Q:\archive\a.txt", TargetPath.Resolve([@"Q:\work\a.txt"], @"\archive\", @"Q:\work").Single().Target);
        Assert.Equal(@"C:\x y\b", PathUtil.FromInput(" \"b\" ", @"C:\x y"));
        Assert.Equal(@"new\deep", PathUtil.WithoutLooseEnds("new./deep. "));
    }

    /// <summary>Without its dot, the name of a directory that exists would lead to another one.</summary>
    [Fact]
    public void New_files_come_into_directories_whose_names_end_in_a_dot()
    {
        using var temp = new TempDirectory();
        string dot = temp["report."];
        Directory.CreateDirectory(PathUtil.Extended(dot));
        try
        {
            Assert.Equal(dot + @"\a.zip", PathUtil.ForNewFile("a.zip. ", dot));
            Assert.Equal(dot + @"\new\a", PathUtil.ForNewFile($"\"{dot}\\new.\\a.\"", @"C:\"));
            Assert.Equal(temp[@"other\a"], PathUtil.ForNewFile("other./a.", temp.Path));
            Assert.Equal(@"C:\x y\b", PathUtil.ForNewFile(" b ", @"C:\x y"));

            string source = temp.File("source.txt"), archive = PathUtil.ForNewFile("a.zip", dot);
            Run.Ok(new PackOperation([source], archive, "zip", System.IO.Compression.CompressionLevel.Fastest) { Prompts = new FakePrompts() });
            Run.Ok(new ChecksumOperation([source], PathUtil.ForNewFile("a.md5", dot), ChecksumKind.Md5) { Prompts = new FakePrompts() });
            Assert.Equal(["a.md5", "a.zip"], NativeFind.List(dot, default).Select(i => i.Name).Order());
            Assert.False(Directory.Exists(PathUtil.Extended(temp["report"])));
        }
        finally { Directory.Delete(@"\\?\" + dot, recursive: true); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);

    [Fact]
    public void Only_files_that_are_written_need_space()
    {
        using var temp = new TempDirectory();
        string source = temp.File(@"from\big.bin"), target = temp[@"to\big.bin"];
        temp.File(@"to\big.bin", "old");
        // Larger than the free space, but without any contents on the disk.
        using (FileStream file = File.OpenWrite(source))
        {
            const uint setSparse = 0x900C4;
            if (!DeviceIoControl(file.SafeFileHandle, setSparse, 0, 0, 0, 0, out _, 0)) return;
            file.SetLength(new DriveInfo(temp.Path).AvailableFreeSpace + (1L << 30));
        }
        TransferOperation Copy(ConflictChoice policy) => new([new TransferItem(temp["from"], temp["to"])], false) { Prompts = new FakePrompts(), Policy = policy };
        Assert.Equal(0, Run.Ok(Copy(ConflictChoice.SkipAll)).Skipped);
        Assert.Equal("old", File.ReadAllText(target));

        TransferOperation tooBig = Copy(ConflictChoice.OverwriteAll);
        tooBig.Run();
        Assert.Equal(OperationState.Failed, tooBig.State);
        Assert.Contains("Not enough free space", tooBig.Error!.Message);
        Assert.Equal("old", File.ReadAllText(target));
    }

    /// <summary>Does something about every error and has it tried again.</summary>
    private sealed class Retry(Action help) : IOperationPrompts
    {
        public List<string> Errors { get; } = [];
        public ErrorChoice OnError(FileOperation operation, string message, string path) { Errors.Add(message); help(); return Errors.Count > 3 ? ErrorChoice.Cancel : ErrorChoice.Retry; }
        public (ConflictChoice, string?) OnConflict(FileOperation operation, Conflict conflict) => (ConflictChoice.Cancel, null);
        public ProtectedChoice OnWriteProtected(FileOperation operation, string path) => ProtectedChoice.Cancel;
        public bool MayChangeProtected(FileOperation operation, string archive) => false;
        public string? AskPassword(FileOperation operation, string archive) => null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Retry_finishes_a_move_whose_source_was_in_use(bool changed)
    {
        using var temp = new TempDirectory();
        string source = temp.File(@"from\a.txt", "first");
        temp.Dir("to");
        if (temp.Network("to") is not { } target) return;
        using var program = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var prompts = new Retry(() =>
        {
            if (changed) program.Write("second version"u8); // saved at last, after the file was copied
            program.Dispose();
        });
        Run.Ok(new TransferOperation([new TransferItem(temp["from"], target + @"\from")], true) { Prompts = prompts });
        Assert.Single(prompts.Errors);
        Assert.Equal(changed ? "second version" : "first", File.ReadAllText(temp[@"to\from\a.txt"]));
        Assert.False(Directory.Exists(temp["from"]));
    }

    [Fact]
    public void Moves_reach_another_volume_below_the_same_drive()
    {
        using var temp = new TempDirectory();
        temp.Dir("other");
        if (temp.Network("other") is not { } unc) return;
        string link = temp["link"];
        try { Directory.CreateSymbolicLink(link, unc); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // needs the developer mode of Windows
        temp.File(@"from\tree\deep\a.txt", "a");
        temp.File(@"from\tree\b.txt", "bb");
        temp.File(@"from\old.txt", "new");
        File.SetAttributes(temp.File(@"other\old.txt", "old"), FileAttributes.ReadOnly);

        TransferOperation operation = Run.Ok(new TransferOperation([new TransferItem(temp[@"from\tree"], link + @"\tree"), new TransferItem(temp[@"from\old.txt"], link + @"\old.txt")], true)
            { Prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Overwrite } });
        Assert.Equal(("a", "bb", "new"), (File.ReadAllText(temp[@"other\tree\deep\a.txt"]), File.ReadAllText(temp[@"other\tree\b.txt"]), File.ReadAllText(temp[@"other\old.txt"])));
        Assert.Empty(Directory.GetFileSystemEntries(temp["from"]));
        Assert.Equal((3, 3, 6, 6), (operation.FilesDone, operation.FilesTotal, operation.BytesDone, operation.BytesTotal));

        // Into a directory that is already there.
        temp.File(@"from\tree\deep\c.txt", "c");
        Run.Ok(new TransferOperation([new TransferItem(temp[@"from\tree"], link + @"\tree")], true) { Prompts = new FakePrompts() });
        Assert.Equal(["a.txt", "c.txt"], Directory.GetFiles(temp[@"other\tree\deep"]).Select(Path.GetFileName).Order());
        Assert.Empty(Directory.GetFileSystemEntries(temp["from"]));
        Directory.Delete(link);
    }

    [Fact]
    public void Volumes_are_found_for_paths_that_do_not_exist_yet()
    {
        using var temp = new TempDirectory();
        string root = Path.GetPathRoot(temp.Path)!;
        Assert.Equal((root, root, root), (Volume.Of(temp[@"new\deep"]), Volume.Of(temp[@"new.\" + new string('n', 250)]), Volume.Of(root)));
        Assert.True(Volume.FreeSpace(temp[@"new\deep"]) > 0);
        Assert.Equal((false, false, true), (PathUtil.IsRemote(temp.Path), PathUtil.IsRemote(""), PathUtil.IsRemote(@"\\server\share")));
        if (temp.Network("") is { } unc) Assert.Equal($@"\\localhost\{root[0]}$\", Volume.Of(unc), ignoreCase: true);
    }

    [Fact]
    public void Comments_of_other_programs_keep_their_encoding()
    {
        using var temp = new TempDirectory();
        Encoding ansi = TextEncoding.Ansi;
        const string old = "a.txt Geräte für Zürich\r\n";
        if (ansi.GetString(ansi.GetBytes(old)) != old) return; // no umlauts in the code page of this computer
        // The second line ends with the mark of Total Commander for comments of several lines.
        byte[] before = [.. ansi.GetBytes(old), .. ansi.GetBytes("\"b c.txt\" eins\\nzwei"), 0x04, 0xC2, .. "\r\n"u8];
        File.WriteAllBytes(temp[Descriptions.FileName], before);
        Assert.Equal(("Geräte für Zürich", "eins\nzwei"), (Descriptions.Read(temp.Path)["a.txt"], Descriptions.Read(temp.Path)["b c.txt"]));

        Descriptions.Write(temp.Path, "neu.txt", "Überblick");
        Assert.Equal([.. before, .. ansi.GetBytes("neu.txt Überblick\r\n")], File.ReadAllBytes(temp[Descriptions.FileName]));
        Descriptions.Write(temp.Path, "neu.txt", "");
        Assert.Equal(before, File.ReadAllBytes(temp[Descriptions.FileName]));

        // A comment that this encoding has no signs for.
        Descriptions.Write(temp.Path, "neu.txt", "привет");
        var all = Descriptions.Read(temp.Path);
        Assert.Equal(("Geräte für Zürich", "eins\nzwei", "привет"), (all["a.txt"], all["b c.txt"], all["neu.txt"]));
        Assert.True(File.ReadAllBytes(temp[Descriptions.FileName]).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
    }

    [Fact]
    public void Comments_of_dos_programs_are_recognized_by_the_file_names()
    {
        using var temp = new TempDirectory();
        const string name = "Übung.txt";
        if (TextEncoding.Oem.GetString(TextEncoding.Oem.GetBytes(name)) != name) return;
        temp.File(name);
        File.WriteAllBytes(temp[Descriptions.FileName], TextEncoding.Oem.GetBytes(name + " Grüße\r\n"));
        Assert.Equal("Grüße", Descriptions.Read(temp.Path)[name]);
    }

    [Fact]
    public void Line_breaks_in_comments_are_marked_and_paths_have_none()
    {
        using var temp = new TempDirectory();
        const string path = @"moved to D:\new\notes", lines = "in D:\\new\nand \\\\server\\name";
        Descriptions.Write(temp.Path, "a.txt", path);
        Descriptions.Write(temp.Path, "b.txt", lines);
        Assert.Equal((path, lines), (Descriptions.Read(temp.Path)["a.txt"], Descriptions.Read(temp.Path)["b.txt"]));
        // As Total Commander writes them: the sign 4, its mark, and backslashes twice, but only then.
        Assert.Equal([.. Encoding.UTF8.GetPreamble(), .. @"a.txt moved to D:\new\notes"u8, .. "\r\n"u8, .. @"b.txt in D:\\new\nand \\\\server\\name"u8, 0x04, 0xC2, .. "\r\n"u8], File.ReadAllBytes(temp[Descriptions.FileName]));

        // The mark is the same byte in every encoding, also after a change of it, and without a line end behind it.
        foreach (Encoding encoding in new[] { TextEncoding.Ansi, TextEncoding.Oem })
        {
            File.Delete(temp[Descriptions.FileName]);
            File.WriteAllBytes(temp[Descriptions.FileName], [.. encoding.GetBytes(@"a.txt one\ntwo"), 0x04, 0xC2, .. "\r\n"u8, .. encoding.GetBytes(@"b.txt C:\nobody"), .. "\r\n"u8, .. encoding.GetBytes(@"c.txt x\ny"), 0x04, 0xC2]);
            Descriptions.Write(temp.Path, "d.txt", "привет");
            var all = Descriptions.Read(temp.Path);
            Assert.Equal(("one\ntwo", @"C:\nobody", "x\ny", "привет"), (all["a.txt"], all["b.txt"], all["c.txt"], all["d.txt"]));
        }
        File.Delete(temp[Descriptions.FileName]);
        File.WriteAllBytes(temp[Descriptions.FileName], [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("a.txt eins\r\n")]);
        Descriptions.Write(temp.Path, "b.txt", lines);
        Assert.Equal(("eins", lines), (Descriptions.Read(temp.Path)["a.txt"], Descriptions.Read(temp.Path)["b.txt"]));
    }

    /// <summary>Windows takes this name for a device wherever it stands, and Git Bash makes such files.</summary>
    [Fact]
    public void A_file_named_nul_is_a_file()
    {
        using var temp = new TempDirectory();
        string nul = temp[@"src\nul"];
        temp.File(@"src\other.txt");
        File.WriteAllText(@"\\?\" + nul, "data");
        try
        {
            Assert.Equal((4L, false), (NativeFind.Get(nul)!.Length, PathUtil.IsValidName("Nul")));
            Assert.False(DeleteOperation.HasRecycleBin(nul));
            Run.Ok(new TransferOperation([new TransferItem(temp["src"], temp["copy"])], false) { Prompts = new FakePrompts() });
            Assert.Equal("data", File.ReadAllText(@"\\?\" + temp[@"copy\nul"]));
            Run.Ok(new TransferOperation([new TransferItem(temp[@"copy\nul"], temp[@"copy\named.txt"])], true) { Prompts = new FakePrompts() });
            Assert.Equal(["named.txt", "other.txt"], NativeFind.List(temp["copy"]).Select(i => i.Name).Order());
            Run.Ok(new DeleteOperation([temp["src"]], DeleteMode.Permanent) { Prompts = new FakePrompts() });
            Assert.False(Directory.Exists(temp["src"]));
        }
        finally
        {
            foreach (string left in new[] { nul, temp[@"copy\nul"] }) if (File.Exists(@"\\?\" + left)) File.Delete(@"\\?\" + left);
        }
    }

    /// <summary>Search results and the flat view name their files by path.</summary>
    private static FileItem ByPath(TempDirectory temp, string relative)
    {
        FileItem item = NativeFind.Get(temp.File(relative))!;
        return new FileItem { Name = relative, FullPath = item.FullPath, Length = item.Length, ModifiedUtcTicks = item.ModifiedUtcTicks, Attributes = item.Attributes };
    }

    [Fact]
    public void Files_of_search_results_can_be_renamed()
    {
        using var temp = new TempDirectory();
        FileItem[] items = [ByPath(temp, @"sub\a.txt"), ByPath(temp, @"other\a.txt")];
        var rows = RenameEngine.Preview(items, new RenamePreset { NameMask = "[N]_[C]" });
        Assert.Equal(["a_1.txt", "a_2.txt"], rows.Select(r => r.NewName));
        Assert.All(rows, r => Assert.Null(r.Error));
        Assert.Empty(RenameEngine.Execute(rows).Errors);
        Assert.True(File.Exists(temp[@"sub\a_1.txt"]) && File.Exists(temp[@"other\a_2.txt"]));

        Assert.All(RenameEngine.Preview([ByPath(temp, @"sub\b.txt")], new RenamePreset { NameMask = "[N]" }), r => Assert.Equal((false, null), (r.Changes, r.Error)));
        Assert.Equal(["p09.jpg", "p10.jpg"], PictureSets.PadNumbers([ByPath(temp, @"set\p9.jpg"), ByPath(temp, @"set\p10.jpg")]).Select(r => r.NewName));
    }

    private static async Task<int> Count(string directory, string text, bool regex = false)
    {
        var engine = new SearchEngine(new SearchQuery { StartPath = directory, Text = text, TextIsRegex = regex });
        await engine.RunAsync(default);
        return engine.Results.Count;
    }

    [Fact]
    public async Task Umlauts_are_found_however_late_they_come()
    {
        using var temp = new TempDirectory();
        string text = string.Concat(Enumerable.Repeat("plain text\r\n", 8000)) + "Müller\r\n";
        if (TextEncoding.Ansi.GetString(TextEncoding.Ansi.GetBytes(text)) != text) return;
        File.WriteAllText(temp["ansi.log"], text, TextEncoding.Ansi);
        File.WriteAllText(temp["utf8.log"], text, new UTF8Encoding(false));
        Assert.Equal((2, 2, 2, 0), (await Count(temp.Path, "Müller"), await Count(temp.Path, "M.ller$", regex: true), await Count(temp.Path, "plain"), await Count(temp.Path, "Möller")));
    }

    [Fact]
    public async Task A_slow_pattern_ends_the_search()
    {
        using var temp = new TempDirectory();
        string unlucky = new string('a', 60) + "!";
        for (int i = 0; i < 30; i++) temp.File($@"{i}\{unlucky}");
        temp.File("aaa");
        SearchEngine Engine(string pattern) => new(new SearchQuery { StartPath = temp.Path, NameIsRegex = true, Masks = pattern });
        var e = await Assert.ThrowsAsync<RegexMatchTimeoutException>(() => Engine("^(?!x)(a+)+$").RunAsync(default).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains(unlucky, e.Message);

        // Without the part in front there is a way that needs no trying.
        SearchEngine fast = Engine("^(a+)+$");
        await fast.RunAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("aaa", Assert.Single(fast.Results).Name);
    }

    [Fact]
    public void Templates_look_at_the_contents_too()
    {
        using var temp = new TempDirectory();
        FileItem with = NativeFind.Get(temp.File("a.txt", "this is obsolete"))!, without = NativeFind.Get(temp.File("b.txt", "this is not"))!, other = NativeFind.Get(temp.File("c.md", "obsolete"))!;
        bool[] Matches(bool not) { var engine = new SearchEngine(new SearchQuery { Masks = "*.txt", Text = "obsolete", NotContaining = not }); return [.. new[] { with, without, other }.Select(i => engine.Matches(i, DateTime.UtcNow.Ticks, default))]; }
        Assert.Equal([true, false, false], Matches(false));
        Assert.Equal([false, true, false], Matches(true));
    }

    [Fact]
    public void Settings_of_others_survive_the_exit()
    {
        using var temp = new TempDirectory();
        double Size() => new SettingsStore(temp.Path).LoadSettings().FontSize;
        var first = new SettingsStore(temp.Path);
        AppSettings settings = first.LoadSettings();
        first.Save(settings);
        var second = new SettingsStore(temp.Path);
        AppSettings newer = second.LoadSettings();
        newer.FontSize = 20;
        second.Save(newer);

        first.SaveOnExit(settings, new SessionState());
        Assert.Equal(20, Size());
        newer.FontSize = 21; // changed without saving, like the width of a column
        second.SaveOnExit(newer, new SessionState());
        Assert.Equal(21, Size());

        var third = new SettingsStore(temp.Path);
        AppSettings defaults;
        using (new FileStream(temp["settings.json"], FileMode.Open, FileAccess.Read, FileShare.None)) defaults = third.LoadSettings();
        Assert.NotNull(third.LoadError);
        defaults.FontSize = 9;
        third.SaveOnExit(defaults, new SessionState());
        Assert.Equal(21, Size());
        third.Save(defaults); // the user has changed something, so a copy of the unknown file is kept
        Assert.Equal(9, Size());
        Assert.Contains("21", File.ReadAllText(temp["settings.json.bad"]));
    }

    [Fact]
    public async Task Programs_that_go_on_running_do_not_hold_up_a_command()
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c \"echo done & start /b waitfor /t 5 {TempDirectory.Nobody}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => output.AppendLine(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        var clock = Stopwatch.StartNew();
        await ProcessEnd.WaitAsync(process);
        Assert.True(clock.ElapsedMilliseconds < 3500, $"{clock.ElapsedMilliseconds} ms");
        Assert.Contains("done", output.ToString());
        Assert.Equal(0, process.ExitCode);
    }
}
