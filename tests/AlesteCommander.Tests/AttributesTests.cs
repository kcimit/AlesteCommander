using System.IO;
using System.Windows.Controls;
using AlesteCommander.Core.Operations;
using AlesteCommander.Dialogs;

namespace AlesteCommander.Tests;

public class AttributesTests
{
    private const FileAttributes ReadOnly = FileAttributes.ReadOnly, Hidden = FileAttributes.Hidden, System = FileAttributes.System, Archive = FileAttributes.Archive;

    private static FakePrompts Run(AttributeChange change, params string[] paths)
    {
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        var operation = new AttributesOperation(paths, change) { Prompts = prompts };
        operation.Run();
        Assert.Equal(OperationState.Completed, operation.State);
        return prompts;
    }

    [Fact]
    public void Attributes_are_set_cleared_or_left_as_they_are()
    {
        using var temp = new TempDirectory();
        string a = temp.File("a.txt"), b = temp.File("b.txt");
        File.SetAttributes(b, Hidden | System | Archive);
        Assert.Empty(Run(new AttributeChange { ReadOnly = true, Hidden = false }, a, b).Errors);
        Assert.Equal((ReadOnly | Archive, ReadOnly | System | Archive), (File.GetAttributes(a), File.GetAttributes(b)));

        // A write protected file takes other times, and loses its protection in the same step.
        var time = new DateTime(2001, 2, 3, 4, 5, 6);
        Assert.Empty(Run(new AttributeChange { Created = time.AddDays(-1), Modified = time, Accessed = time.AddHours(1), ReadOnly = false, Archive = false }, a).Errors);
        Assert.Equal((time.AddDays(-1), time, time.AddHours(1)), (File.GetCreationTime(a), File.GetLastWriteTime(a), File.GetLastAccessTime(a)));
        Assert.Equal(FileAttributes.Normal, File.GetAttributes(a));
        // Only what is asked for changes.
        Assert.Empty(Run(new AttributeChange { Modified = time.AddYears(1) }, b).Errors);
        Assert.Equal(ReadOnly | System | Archive, File.GetAttributes(b));
        Assert.Equal(time.AddYears(1), File.GetLastWriteTime(b));

        FakePrompts missing = Run(new AttributeChange { Hidden = true }, temp["none.txt"], a);
        Assert.Single(missing.Errors);
        Assert.Equal(Hidden, File.GetAttributes(a));
    }

    [Fact]
    public void Inside_of_directories_only_when_asked_and_not_behind_links()
    {
        using var temp = new TempDirectory();
        string top = temp.Dir("top"), inner = temp.File(@"top\inner\deep.txt"), far = temp.File(@"other\far.txt");
        string link = temp.Junction(@"top\link", temp["other"]);
        DateTime farTime = File.GetLastWriteTime(far), otherTime = Directory.GetLastWriteTime(temp["other"]);

        Run(new AttributeChange { Hidden = true }, top);
        Assert.Equal((true, false), (File.GetAttributes(top).HasFlag(Hidden), File.GetAttributes(inner).HasFlag(Hidden)));

        var time = new DateTime(2010, 1, 2, 12, 0, 0);
        Assert.Empty(Run(new AttributeChange { System = true, Modified = time, Recursive = true }, top).Errors);
        foreach (string path in new[] { top, temp[@"top\inner"], inner, link })
            Assert.Equal((path, true, time), (path, File.GetAttributes(path).HasFlag(System), File.GetLastWriteTime(path)));
        // The link itself changes, and what it points to stays as it was.
        foreach (string path in new[] { temp["other"], far }) Assert.False(File.GetAttributes(path).HasFlag(System), path);
        Assert.Equal((farTime, otherTime), (File.GetLastWriteTime(far), Directory.GetLastWriteTime(temp["other"])));
    }
}

[Collection("ui")]
public sealed class AttributesDialogTests(UiThread ui)
{
    [Fact]
    public Task Change_attributes_shows_what_the_marked_files_have_in_common() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { temp.File(@"left\a.txt"); temp.File(@"left\b.txt"); temp.File(@"left\dir\inner.txt"); });
        string a = test.Temp[@"left\a.txt"], b = test.Temp[@"left\b.txt"], inner = test.Temp[@"left\dir\inner.txt"];
        File.SetAttributes(b, FileAttributes.Hidden | FileAttributes.Archive);
        await test.Main.Left_.RefreshAsync();
        test.Main.Left_.Mark(i => i.Name is "a.txt" or "b.txt", true);

        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_SetFileProperties"));
        AttributesDialog dialog = await Ui.Window<AttributesDialog>();
        CheckBox Box(string text) => Ui.All<CheckBox>(dialog).Single(c => c.Content as string == text);
        // Where they differ, the box has a dash and leaves each as it is.
        Assert.Equal(new bool?[] { false, null, false, true }, new[] { "Read only", "Hidden", "System", "Archive" }.Select(t => Box(t).IsChecked));
        Assert.False(Box("Including subfolders").IsEnabled);
        Box("Read only").IsChecked = true;
        TextBox modified = Ui.All<TextBox>(dialog).ElementAt(1);
        modified.Text = "31.02.2001 04:05:06";
        Assert.True(Box("Modified:").IsChecked);
        Assert.False(Ui.All<Button>(dialog).Single(c => c.Content as string == "OK").IsEnabled);
        modified.Text = "03.02.2001 04:05:06";
        await Ui.Shot(dialog, "attributes");
        await Ui.Click(dialog, "OK");
        await Ui.Until(() => File.GetAttributes(b).HasFlag(FileAttributes.ReadOnly), "the change");
        Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Archive, File.GetAttributes(a));
        Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive, File.GetAttributes(b));
        Assert.Equal(new DateTime(2001, 2, 3, 4, 5, 6), File.GetLastWriteTime(a));
        await Ui.Until(() => test.Main.Left_.Tab.View.Single(i => i.Name == "a.txt").IsReadOnly, "the panel");

        // With what is inside, all boxes begin with a dash, as the files there are not known.
        test.Main.Left_.Mark(_ => true, false, includeDirectories: true);
        test.Main.Left_.SelectName("dir");
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_SetFileProperties"));
        dialog = await Ui.Window<AttributesDialog>();
        Assert.Equal(new bool?[] { false, false, false, false }, new[] { "Read only", "Hidden", "System", "Archive" }.Select(t => Box(t).IsChecked));
        Box("Including subfolders").IsChecked = true;
        Assert.All(new[] { "Read only", "Hidden", "System", "Archive" }, t => Assert.Null(Box(t).IsChecked));
        Box("Hidden").IsChecked = true;
        await Ui.Click(dialog, "OK");
        await Ui.Until(() => File.GetAttributes(inner).HasFlag(FileAttributes.Hidden), "the file inside");
        Assert.True(File.GetAttributes(test.Temp[@"left\dir"]).HasFlag(FileAttributes.Hidden));
        Assert.False(File.GetAttributes(inner).HasFlag(FileAttributes.ReadOnly));
    });
}
