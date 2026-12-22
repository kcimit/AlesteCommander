using System.IO;
using System.Text;
using AlesteCommander.Core.Compare;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;
using AlesteCommander.ViewModels;

namespace AlesteCommander.Tests;

/// <summary>Side-by-side compare without a window.</summary>
public sealed class CompareTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeDialogs _dialogs = new();

    public void Dispose() => _temp.Dispose();

    private static List<DiffBlock> Diff(string left, string right) => TextDiff.Compare(left.ToCharArray(), right.ToCharArray(), EqualityComparer<char>.Default);

    /// <summary>Puts the right side together from the left one and the differences.</summary>
    private static string Apply(string left, string right, List<DiffBlock> blocks)
    {
        var result = new StringBuilder();
        int x = 0;
        foreach (DiffBlock block in blocks)
        {
            result.Append(left, x, block.Left - x);
            Assert.Equal(block.Right, result.Length); // everything between the blocks is equal
            result.Append(right, block.Right, block.RightCount);
            x = block.Left + block.LeftCount;
        }
        return result.Append(left, x, left.Length - x).ToString();
    }

    [Theory]
    [InlineData("", "", 0)]
    [InlineData("abc", "abc", 0)]
    [InlineData("", "abc", 1)]
    [InlineData("abc", "", 1)]
    [InlineData("abc", "axc", 1)]
    [InlineData("abcd", "abxcd", 1)]
    [InlineData("aXbcYd", "abcd", 2)]
    public void Differences_of_short_texts(string left, string right, int expected)
    {
        var blocks = Diff(left, right);
        Assert.Equal(expected, blocks.Count);
        Assert.Equal(right, Apply(left, right, blocks));
    }

    [Fact]
    public void Differences_always_lead_from_one_side_to_the_other()
    {
        var random = new Random(5);
        for (int round = 0; round < 3000; round++)
        {
            // Few letters give many repetitions, many letters give unique anchors.
            int letters = random.Next(1, 4) switch { 1 => 2, 2 => 6, _ => 60 };
            string Text() => new(Enumerable.Range(0, random.Next(0, 60)).Select(_ => (char)('0' + random.Next(letters))).ToArray());
            string left = Text(), right = random.Next(3) == 0 ? Text() : left;
            for (int i = random.Next(6); i > 0 && right.Length > 0; i--)
            {
                int at = random.Next(right.Length);
                right = random.Next(2) == 0 ? right.Remove(at, 1) : right.Insert(at, ((char)('0' + random.Next(letters))).ToString());
            }
            var blocks = Diff(left, right);
            Assert.Equal(right, Apply(left, right, blocks));
            // Two blocks never touch, and a block is never empty.
            Assert.All(blocks, b => Assert.True(b.LeftCount + b.RightCount > 0));
            for (int i = 1; i < blocks.Count; i++) Assert.True(blocks[i - 1].Left + blocks[i - 1].LeftCount < blocks[i].Left);
        }
    }

    [Fact]
    public async Task Completely_different_files_take_no_longer()
    {
        var left = Enumerable.Range(0, 60000).Select(i => (i * 7 % 50).ToString()).ToList();
        var right = Enumerable.Range(0, 60000).Select(i => (i * 11 % 53).ToString()).ToList();
        Assert.NotEmpty(await Task.Run(() => TextDiff.Compare(left, right, StringComparer.Ordinal)).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private TextDocument Document(string name, string text, Encoding? encoding = null)
    {
        string path = _temp.File(name);
        File.WriteAllText(path, text, encoding ?? TextEncoding.Utf8);
        return new TextDocument(path, File.ReadAllBytes(path));
    }

    private static string Cells(Comparison comparison) => string.Join(" ", Enumerable.Range(0, comparison.RowCount).Select(r =>
        $"{comparison.Cell(r, false)?.Text ?? "-"}{(comparison.DifferenceAt(r) >= 0 ? "|" : "=")}{comparison.Cell(r, true)?.Text ?? "-"}"));

    [Fact]
    public void Files_after_the_year_9999_can_be_compared_and_watched()
    {
        TextDocument Late(string text)
        {
            string path = Document("a", text).Path;
            FileTimes.Set(path, FileTimes.Year19860);
            return new TextDocument(path, File.ReadAllBytes(path));
        }
        TextDocument left = Late("one");
        Assert.False(left.IsChangedOnDisk);
        FileTimes.Set(left.Path, FileTimes.Year19860 + 1);
        Assert.True(left.IsChangedOnDisk);
        left = Late("one");
        File.Delete(left.Path);
        Assert.True(left.IsChangedOnDisk);
    }

    [Fact]
    public void Lines_stand_side_by_side()
    {
        var comparison = new TextComparison(Document("a", "one\ntwo\nthree\nfour\n"), Document("b", "one\n2\nthree\nnew\nfour\nend"));
        Assert.Equal("one=one two|2 three=three -|new four=four -|end", Cells(comparison));
        Assert.Equal([(1, 1), (3, 1), (5, 1)], comparison.Differences);
        Assert.Equal((0, -2, -1 - 3), (comparison.DifferenceAt(1), comparison.DifferenceAt(2), comparison.DifferenceAt(99)));
        Assert.Equal("5", comparison.Cell(4, true)!.Label);
    }

    [Fact]
    public void Changed_words_are_found_in_expanded_lines()
    {
        var comparison = new TextComparison(Document("a", "\tint count = 10;"), Document("b", "\tint number = 10;\u0001"));
        CompareCell left = comparison.Cell(0, false)!, right = comparison.Cell(0, true)!;
        Assert.Equal(("        int count = 10;", "        int number = 10;·"), (left.Text, right.Text));
        Assert.Equal([(12, 5)], left.Changes);
        Assert.Equal([(12, 6), (24, 1)], right.Changes);
    }

    [Fact]
    public void Case_and_blanks_can_be_ignored()
    {
        TextDocument left = Document("a", "Hello  World\nx"), right = Document("b", "hello world \ny");
        Assert.Single(new TextComparison(left, right).Differences);
        Assert.Equal([(0, 2)], new TextComparison(left, right, ignoreCase: true).Differences);
        var comparison = new TextComparison(left, right, ignoreCase: true, ignoreSpace: true);
        Assert.Equal([(1, 1)], comparison.Differences);
        Assert.Empty(comparison.Cell(0, true)!.Changes);
    }

    [Fact]
    public void Copied_lines_keep_the_format_of_the_target()
    {
        TextDocument left = Document("a", "ä\r\nb\r\nc", TextEncoding.Utf8Bom), right = Document("b", "x\ny\n", Encoding.Unicode);
        new TextComparison(left, right).Copy(0, toRight: true);
        Assert.Equal(["ä\n", "b\n", "c"], right.Lines.Select(l => l.Text + l.End));
        right.Save();
        Assert.Equal([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("ä\nb\nc")], File.ReadAllBytes(right.Path));
        Assert.False(right.IsModified || right.IsChangedOnDisk);

        // A last line without a line break gets one when lines follow it.
        TextDocument shorter = Document("c", "1\r\n2"), longer = Document("d", "1\r\n2\r\n3\r\n");
        TextEdit undo = new TextComparison(shorter, longer).Copy(0, toRight: false);
        Assert.Equal(["1\r\n", "2\r\n", "3\r\n"], shorter.Lines.Select(l => l.Text + l.End));
        Assert.True(shorter.IsModified);
        shorter.Undo(undo);
        Assert.Equal(["1\r\n", "2"], shorter.Lines.Select(l => l.Text + l.End));
        Assert.False(shorter.IsModified);
    }

    [Fact]
    public void Text_that_cannot_be_written_is_not_lost()
    {
        TextDocument ansi = Document("a", "grün\nx\n", TextEncoding.Ansi), utf8 = Document("b", "grün\n→ 漢字\n");
        Assert.Equal((TextEncoding.Ansi.CodePage, true), (ansi.Encoding.CodePage, ansi.IsLossless));
        new TextComparison(ansi, utf8).Copy(0, toRight: false);
        Assert.Throws<InvalidOperationException>(ansi.Save);
        Assert.Equal("grün\nx\n", File.ReadAllText(ansi.Path, TextEncoding.Ansi));
    }

    [Fact]
    public void Bytes_are_compared_at_the_same_offset()
    {
        byte[] left = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray(), right = [.. left.Take(90)];
        right[20] = 0xFF;
        right[40] = 0xFF;
        var comparison = new BinaryComparison(left, right);
        Assert.Equal(7, comparison.RowCount);
        Assert.Equal([(1, 2), (5, 2)], comparison.Differences);
        CompareCell cell = comparison.Cell(1, true)!;
        Assert.Equal(("00000010", "10 11 12 13 FF"), (cell.Label, cell.Text[..14]));
        Assert.Equal([(12, 2), (54, 1)], cell.Changes);
        Assert.Null(comparison.Cell(6, true));
        Assert.Empty(new BinaryComparison(left, left).Differences);
        Assert.Equal([(0, 1)], new BinaryComparison([], [1]).Differences);
    }

    // ---------------------------------------------------------------- view model

    /// <summary>In the program, one thread does it all. Without this, a test could read the status while another thread is just about to write it.</summary>
    private sealed class OneByOne : SynchronizationContext
    {
        private readonly Lock _lock = new();
        private Task _last = Task.CompletedTask;

        public override void Post(SendOrPostCallback action, object? state)
        {
            lock (_lock) _last = _last.ContinueWith(_ =>
            {
                SetSynchronizationContext(this);
                try { action(state); }
                finally { SetSynchronizationContext(null); }
            }, TaskScheduler.Default);
        }
    }

    private CompareViewModel Model(string left, string right)
    {
        SynchronizationContext.SetSynchronizationContext(new OneByOne());
        string a = _temp.File("left.txt", left), b = _temp.File("right.txt", right);
        return new CompareViewModel(new FakeHost(_temp["config"]), _dialogs, a, b);
    }

    private static async Task Done(CompareViewModel model)
    {
        while (model.IsBusy) await Task.Delay(5);
    }

    [Fact]
    public async Task Differences_are_stepped_through_and_copied()
    {
        CompareViewModel model = Model("a\n1\nb\n2\nc\n", "a\nx\nb\ny\nc\nz\n");
        var rows = new List<int>();
        model.RowRequested += rows.Add;
        await model.LoadAsync();
        Assert.Equal(("Difference 1 of 3", 0), (model.Status, model.Current));
        Assert.False(model.PreviousCommand.CanExecute() || model.UndoCommand.CanExecute() || model.SaveCommand.CanExecute());
        model.NextCommand.Execute();
        model.LastCommand.Execute();
        Assert.False(model.NextCommand.CanExecute());
        model.Select(0); // no difference there
        Assert.Equal(2, model.Current);
        model.Select(3);
        Assert.Equal((1, "1,3,5"), (model.Current, string.Join(",", rows)));

        model.CopyRightCommand.Execute();
        await Done(model);
        Assert.Equal("Difference 2 of 2", model.Status);
        Assert.StartsWith("* ", model.RightTitle);
        model.CopyLeftCommand.Execute();
        await Done(model);
        Assert.True(model.SaveCommand.CanExecute());
        model.SaveCommand.Execute();
        Assert.Equal(("a\n1\nb\n2\nc\nz\n", "a\nx\nb\n2\nc\nz\n"), (File.ReadAllText(model.LeftPath), File.ReadAllText(model.RightPath)));
        Assert.False(model.IsModified);

        model.UndoCommand.Execute(); // undoing what was saved is a change again
        await Done(model);
        model.UndoCommand.Execute();
        await Done(model);
        Assert.True(model.IsModified);
        Assert.Equal("Difference 1 of 3", model.Status);
    }

    [Fact]
    public async Task Unsaved_changes_are_asked_about()
    {
        CompareViewModel model = Model("a", "b");
        await model.LoadAsync();
        Assert.True(model.CanClose());
        model.CopyRightCommand.Execute();
        await Done(model);
        _dialogs.Chosen = -1;
        Assert.False(model.CanClose());
        _dialogs.Chosen = 1;
        Assert.True(model.CanClose());
        Assert.Equal("b", File.ReadAllText(model.RightPath));

        File.WriteAllText(model.RightPath, "changed elsewhere");
        (_dialogs.Chosen, _dialogs.Agree) = (0, false);
        Assert.False(model.CanClose());
        Assert.Equal("changed elsewhere", File.ReadAllText(model.RightPath));
        _dialogs.Agree = true;
        Assert.True(model.CanClose());
        Assert.Equal("a", File.ReadAllText(model.RightPath));
    }

    [Fact]
    public async Task Equal_texts_say_what_else_is_different()
    {
        CompareViewModel model = Model("A\r\nb", "a\nb");
        await model.LoadAsync();
        model.IgnoreCase = true;
        await Done(model);
        Assert.Equal((-1, "The same text. Different are only the line breaks and what is ignored."), (model.Current, model.Status));
        Assert.False(model.CopyLeftCommand.CanExecute());
        File.WriteAllText(model.LeftPath, "a\nb");
        await model.LoadAsync();
        Assert.Equal("The files are identical.", model.Status);
    }

    [Fact]
    public async Task Text_is_found_on_both_sides()
    {
        CompareViewModel model = Model("a\nneedle\nb\n", "a\nx\nb\nNeedle\n");
        await model.LoadAsync();
        var rows = new List<int>();
        model.RowRequested += rows.Add;
        _dialogs.Answer = "needle";
        await model.FindAsync(ask: true);
        Assert.Equal((1, "0-6", ""), Shown(model.Found!));
        await model.FindAsync(ask: false);
        Assert.Equal((3, "", "0-6"), Shown(model.Found!));
        await model.FindAsync(ask: false);
        Assert.Equal([1, 3, 1], rows);
        _dialogs.Answer = "nothing";
        await model.FindAsync(ask: true);
        Assert.Equal("\"nothing\" was not found.", Assert.Single(_dialogs.Messages));
        Assert.Null(model.Found);

        static (int, string, string) Shown(CompareHit hit) => (hit.Row, Places(hit.Left), Places(hit.Right));
    }

    private static string Places(IEnumerable<(int Start, int Length)> places) => string.Join(" ", places.Select(p => $"{p.Start}-{p.Length}"));

    [Fact]
    public void All_places_in_a_row_are_found_as_they_are_displayed()
    {
        var text = new TextComparison(Document("a", "x\n\tab AB\n"), Document("b", "x\nab\n"));
        CompareHit hit = text.Find("ab", -1)!;
        Assert.Equal((1, "8-2 11-2", "0-2"), (hit.Row, Places(hit.Left), Places(hit.Right))); // the tab is wider than one character
        Assert.Equal(1, text.Find("ab", 1)!.Row); // once around

        var bytes = new BinaryComparison([.. new byte[40], 0x41, 0x42], new byte[40]);
        hit = bytes.Find("41 42", -1)!;
        Assert.Equal((2, "25-5", ""), (hit.Row, Places(hit.Left), Places(hit.Right)));
        Assert.Equal("41 42", bytes.Cell(2, false)!.Text.Substring(25, 5));
        Assert.Equal("58-2", Places(bytes.Find("ab", -1)!.Left));
        Assert.Null(bytes.Find("99", -1));
    }

    [Fact]
    public async Task A_search_can_be_stopped_and_finds_nothing_in_what_is_no_longer_shown()
    {
        CompareViewModel model = Model("a", "b");
        File.WriteAllBytes(model.LeftPath, new byte[40 << 20]);
        await model.LoadAsync();
        string status = model.Status;
        _dialogs.Answer = "not there";
        Task search = model.FindAsync(ask: true);
        Assert.True(model.IsSearching && !model.FindNextCommand.CanExecute());
        Assert.StartsWith("Searching", model.Status);
        model.StopSearch();
        Assert.Equal((false, status), (model.IsSearching, model.Status));
        await search.WaitAsync(TimeSpan.FromSeconds(5));

        search = model.FindAsync(ask: true);
        File.WriteAllText(model.LeftPath, "text");
        await model.LoadAsync();
        await search.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(model.IsSearching);
        Assert.Empty(_dialogs.Messages);
    }

    /// <summary>The window goes on drawing the old one until the next is ready.</summary>
    [Fact]
    public void A_comparison_keeps_its_lines_when_the_files_change()
    {
        TextDocument left = Document("a", "1\n2\n"), right = Document("b", "1\n2\n3\n4\n");
        var comparison = new TextComparison(left, right);
        TextEdit undo = comparison.Copy(0, toRight: true);
        Assert.Equal(2, right.Lines.Count);
        Assert.Equal(("4", null), (comparison.Cell(3, true)!.Text, comparison.Cell(3, false)));
        Assert.Equal(3, comparison.Find("4", -1)!.Row);
        right.Undo(undo);
        Assert.Equal(["1", "2", "3", "4"], right.Lines.Select(l => l.Text));
    }

    [Fact]
    public async Task Other_files_are_shown_as_bytes_and_missing_ones_reported()
    {
        CompareViewModel model = Model("a", "b");
        File.WriteAllBytes(model.LeftPath, [0, 1, 2]);
        await model.LoadAsync();
        Assert.IsType<BinaryComparison>(model.Content);
        Assert.False(model.IsText || model.CopyLeftCommand.CanExecute());
        File.Delete(model.LeftPath);
        await model.LoadAsync();
        Assert.Single(_dialogs.Messages);
        Assert.Null(model.Content);
    }

    // ---------------------------------------------------------------- camera raw files

    private static byte[] Jpeg(int width, int height, int size, int frame = 0xC0)
    {
        // A thumbnail inside of the EXIF segment, as cameras write it.
        byte[] thumbnail = [0xFF, 0xD8, 0xFF, 0xC0, 0, 11, 8, 0, 100, 0, 100, 1, 1, 0x11, 0, 0xFF, 0xDA, 0, 2, 1, 2, 3, 0xFF, 0xD9];
        return [0xFF, 0xD8, 0xFF, 0xE1, 0, (byte)(thumbnail.Length + 2), .. thumbnail, 0xFF, (byte)frame, 0, 11, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 1, 1, 0x11, 0, 0xFF, 0xDA, 0, 2, .. Enumerable.Repeat((byte)7, size), 0xFF, 0xD9];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Largest_picture_of_a_raw_file_is_found(bool bigEndian)
    {
        byte[] Number(int value, int size) { byte[] bytes = BitConverter.GetBytes(value)[..size]; if (bigEndian) Array.Reverse(bytes); return bytes; }
        byte[] big = Jpeg(1600, 1200, 5000);
        // Header, one directory with two entries, a small picture, the big one across a block border, sensor data as lossless JPEG.
        byte[] head = [.. bigEndian ? "MM"u8 : "II"u8, .. Number(42, 2), .. Number(8, 4), .. Number(2, 2), .. Number(0x0100, 2), .. Number(3, 2), .. Number(1, 4), .. Number(99, 2), 0, 0, .. Number(0x0112, 2), .. Number(3, 2), .. Number(1, 4), .. Number(6, 2), 0, 0, 0, 0, 0, 0];
        byte[] small = Jpeg(160, 120, 100);
        string path = _temp.File("x.nef");
        File.WriteAllBytes(path, [.. head, .. small, .. new byte[(1 << 20) - head.Length - small.Length - 1], .. big, .. Jpeg(6000, 4000, 3000, 0xC3)]);
        RawPreview preview = RawImage.ReadPreview(path)!;
        Assert.Equal((1600, 1200, (ushort?)6), (preview.Width, preview.Height, preview.Orientation));
        Assert.Equal(big, preview.Jpeg);
    }

    [Fact]
    public void Raw_file_without_picture()
    {
        Assert.True(RawImage.IsRaw("A.CR3") && RawImage.IsRaw("b.rw2") && !RawImage.IsRaw("c.jpg"));
        Assert.Null(RawImage.ReadPreview(_temp.File("a.arw", "")));
        Assert.Null(RawImage.ReadPreview(_temp.File("b.arw", new string('x', 3 << 20))));
    }
}
