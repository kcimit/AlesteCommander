using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;

namespace AlesteCommander.Tests;

/// <summary>
/// Directories are closed by their rights here, as "C:\Program Files" is, and are only open while the helper does one of its steps. So no test needs real administrator rights,
/// but none shows either what Windows does with them.
/// </summary>
public sealed class AdministratorTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly List<Action<bool>> _locks = [];

    public AdministratorTests() => Administrator.Around = step =>
    {
        foreach (var close in _locks) close(false);
        try { step(); }
        finally { foreach (var close in _locks) close(true); }
    };

    public void Dispose()
    {
        Administrator.Around = step => step();
        foreach (var close in _locks) close(false);
        _temp.Dispose();
    }

    private static FileSystemAccessRule Deny(FileSystemRights rights) => new(WindowsIdentity.GetCurrent().User!, rights, AccessControlType.Deny);

    /// <summary>Nothing can be made or removed in the directory.</summary>
    private string Close(string relative, FileSystemRights rights = FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.DeleteSubdirectoriesAndFiles)
    {
        string path = _temp.Dir(relative);
        Lock(closed =>
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists) return;
            DirectorySecurity all = info.GetAccessControl(AccessControlSections.Access);
            if (closed) all.AddAccessRule(Deny(rights)); else all.RemoveAccessRuleAll(Deny(rights));
            info.SetAccessControl(all);
        });
        return path;
    }

    /// <summary>A directory in a closed one that cannot be removed.</summary>
    private string FixedDirectory(string relative) => Close(relative, FileSystemRights.Delete);

    /// <summary>
    /// As under "C:\Program Files": the user may only read what is made there. The helper of the tests is the same user, so that one may change rights and owners as well, which an operation never tries.
    /// </summary>
    private string CloseForReading(string relative)
    {
        string path = _temp.Dir(relative);
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User!;
        var rights = new DirectorySecurity();
        rights.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        rights.AddAccessRule(new(user, FileSystemRights.FullControl, AccessControlType.Allow));
        rights.AddAccessRule(new(user, FileSystemRights.ReadAndExecute | FileSystemRights.WriteAttributes | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(rights);
        return Close(relative);
    }

    /// <summary>A file in a closed directory that cannot be removed.</summary>
    private string Fixed(string relative, string content)
    {
        string path = _temp.File(relative, content);
        Lock(closed =>
        {
            var info = new FileInfo(path);
            if (!info.Exists) return;
            FileSecurity rights = info.GetAccessControl(AccessControlSections.Access);
            if (closed) rights.AddAccessRule(Deny(FileSystemRights.Delete)); else rights.RemoveAccessRuleAll(Deny(FileSystemRights.Delete));
            info.SetAccessControl(rights);
        });
        return path;
    }

    private void Lock(Action<bool> close) { _locks.Add(close); close(true); }

    private static FakePrompts Answers(params ErrorChoice[] answers) => new() { DeniedAnswers = new(answers), ErrorAnswer = ErrorChoice.Skip };

    private static TransferOperation Transfer(FakePrompts prompts, bool move, string target, params string[] sources) =>
        Run.Ok(new TransferOperation([.. sources.Select(s => new TransferItem(s, Path.Combine(target, Path.GetFileName(s))))], move) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll });

    private static string Rights(string file) => new FileInfo(file).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner);

    private static string[] Names(string directory) => [.. Directory.GetFileSystemEntries(directory).Select(e => Path.GetFileName(e)!).Order(StringComparer.Ordinal)];

    [Fact]
    public void Copies_into_a_closed_directory_as_administrator()
    {
        if (Environment.IsPrivilegedProcess) return;
        string first = _temp.File(@"from\a.txt", "one"), tree = _temp.Dir(@"from\tree"), beside = _temp.File(@"closed\beside.txt");
        _temp.File(@"from\tree\sub\b.txt", "two");
        var time = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(tree, time);
        string closed = Close("closed");
        Assert.True(Administrator.IsClosed(closed));

        FakePrompts prompts = Answers();
        Assert.Equal(2, Transfer(prompts, false, closed, first, tree).Skipped);
        Assert.Equal(["beside.txt"], Names(closed));
        Assert.Equal(0, prompts.Helpers);

        prompts = Answers(ErrorChoice.AsAdministrator);
        TransferOperation operation = Transfer(prompts, false, closed, first, tree);
        Assert.Equal(0, operation.Skipped);
        Assert.Single(prompts.Denied); // it counts for the directory and everything below
        Assert.Equal((1, 0), (prompts.Helpers, prompts.Errors.Count));
        Assert.Equal(["a.txt", "beside.txt", "tree"], Names(closed));
        Assert.Equal("one", File.ReadAllText(Path.Combine(closed, "a.txt")));
        Assert.Equal("two", File.ReadAllText(Path.Combine(closed, @"tree\sub\b.txt")));
        Assert.Equal(time, Directory.GetLastWriteTimeUtc(Path.Combine(closed, "tree")));
        Assert.Equal(Rights(beside), Rights(Path.Combine(closed, "a.txt"))); // not those of the temporary directory
        Assert.True(File.Exists(first));
        Assert.Equal((operation.FilesTotal, operation.BytesTotal), (operation.FilesDone, operation.BytesDone));
    }

    [Fact]
    public void Replaces_a_file_as_administrator_and_keeps_its_rights()
    {
        if (Environment.IsPrivilegedProcess) return;
        string source = _temp.File(@"from\a.txt", "new"), old = _temp.File(@"closed\a.txt", "old");
        var created = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetCreationTimeUtc(old, created);
        var info = new FileInfo(old);
        FileSecurity own = info.GetAccessControl(AccessControlSections.Access);
        own.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ReadData, AccessControlType.Allow));
        info.SetAccessControl(own);
        string before = Rights(old);
        File.SetAttributes(old, FileAttributes.ReadOnly);
        string closed = Close("closed");

        using (new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            FakePrompts inUse = Answers(ErrorChoice.AsAdministrator);
            Transfer(inUse, true, closed, source);
            Assert.Single(inUse.Errors);
        }
        Assert.Equal(("old", "new"), (File.ReadAllText(old), File.ReadAllText(source)));
        Assert.True(File.GetAttributes(old).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(["a.txt"], Names(closed));

        Transfer(Answers(ErrorChoice.AsAdministrator), true, closed, source);
        Assert.Equal("new", File.ReadAllText(old));
        Assert.Equal((before, created), (Rights(old), File.GetCreationTimeUtc(old)));
        Assert.False(File.Exists(source));
        Assert.Equal(["a.txt"], Names(closed));
    }

    /// <summary>The copy has the rights of its place already when the old file turns out to be in use, and the user may not delete it any more.</summary>
    [Fact]
    public void Retry_replaces_a_file_after_its_program_was_closed()
    {
        if (Environment.IsPrivilegedProcess) return;
        string source = _temp.File(@"from\a.txt", "new"), old = _temp.File(@"closed\a.txt", "old");
        File.SetAttributes(source, FileAttributes.ReadOnly); // the copy is so as well, and has to be written to the drive nevertheless
        string closed = CloseForReading("closed");
        var program = new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.Read);
        FakePrompts prompts = Answers(ErrorChoice.AsAdministrator);
        (prompts.ErrorAnswer, prompts.BeforeAnswer) = (ErrorChoice.Retry, () => { Assert.Single(prompts.Errors); program.Dispose(); });
        Transfer(prompts, false, closed, source);
        Assert.Single(prompts.Errors);
        Assert.Equal("new", File.ReadAllText(old));
        Assert.True(File.GetAttributes(old).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(["a.txt"], Names(closed));
        File.SetAttributes(source, FileAttributes.Normal);
        File.SetAttributes(old, FileAttributes.Normal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replaces_a_file_by_another_one_from_the_same_closed_directory(bool move)
    {
        if (Environment.IsPrivilegedProcess) return;
        string source = _temp.File(@"closed\default.txt", "new"), old = _temp.File(@"closed\used.txt", "old"), closed = CloseForReading("closed");
        FakePrompts prompts = Answers(ErrorChoice.AsAdministrator, ErrorChoice.AsAdministrator);
        Run.Ok(new TransferOperation([new TransferItem(source, old)], move) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll });
        Assert.Empty(prompts.Errors);
        Assert.Equal("new", File.ReadAllText(old));
        Assert.Equal(move ? ["used.txt"] : ["default.txt", "used.txt"], Names(closed));
    }

    /// <summary>Where no new file can be made, one that is there may still be the user's.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Writes_into_a_file_of_the_user_in_a_closed_directory_without_an_administrator(bool move)
    {
        if (Environment.IsPrivilegedProcess) return;
        string source = _temp.File(@"from\a.txt", "new"), old = _temp.File(@"closed\a.txt", "old"), other = _temp.File(@"from\b.txt"), closed = Close("closed");
        FakePrompts prompts = Answers();
        prompts.ConflictAnswer = ConflictChoice.Overwrite;
        TransferOperation operation = Run.Ok(new TransferOperation([new(source, old), new(other, Path.Combine(closed, "b.txt"))], move) { Prompts = prompts });
        Assert.Empty(prompts.Errors);
        Assert.Equal([closed], prompts.Denied); // only for the new file
        Assert.Contains("written into the old file", Assert.Single(prompts.Notes));
        Assert.Equal(("new", move), (File.ReadAllText(old), !File.Exists(source)));
        Assert.Equal((operation.FilesTotal, operation.BytesTotal), (operation.FilesDone, operation.BytesDone));

        // Who has agreed to an administrator gets the old file replaced instead.
        prompts = Answers(ErrorChoice.AllAsAdministrator);
        File.WriteAllText(source, "newer");
        Transfer(prompts, move, closed, other, source);
        Assert.Equal((1, 0, 0), (prompts.Denied.Count, prompts.Conflicts, prompts.Errors.Count));
        Assert.Equal("newer", File.ReadAllText(old));
    }

    /// <summary>Everybody may make directories in "C:\", but no files.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Links_to_directories_need_only_the_right_to_make_directories(bool move)
    {
        if (Environment.IsPrivilegedProcess) return;
        string file = _temp.File(@"from\a.txt"), link = _temp.Junction(@"from\link", _temp.Dir("real")), closed = Close("closed", FileSystemRights.CreateFiles);
        FakePrompts prompts = Answers();
        Transfer(prompts, move, closed, link, file);
        Assert.Equal([closed], prompts.Denied); // for the file
        Assert.Equal(["link"], Names(closed));
        Assert.Equal(_temp["real"], new DirectoryInfo(Path.Combine(closed, "link")).LinkTarget);
        Assert.Equal(!move, Directory.Exists(link));
        Directory.Delete(Path.Combine(closed, "link")); // .NET does not delete it with the directories around it
    }

    /// <summary>Source and target are the same here, so nothing may be copied and then removed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Changes_only_upper_and_lower_case_in_a_closed_directory(bool isFixed)
    {
        if (Environment.IsPrivilegedProcess) return;
        string directory = _temp.Dir(@"closed\Tools"), file = _temp.File(@"closed\Readme.txt", "text"), closed = _temp["closed"];
        _temp.Dir(@"closed\Tools\empty");
        if (isFixed) { FixedDirectory(@"closed\Tools"); Fixed(@"closed\Readme.txt", "text"); }
        Close("closed");
        FakePrompts Rename(params ErrorChoice[] answers)
        {
            FakePrompts prompts = Answers(answers);
            Run.Ok(new TransferOperation([new(directory, Path.Combine(closed, "tools")), new(file, Path.Combine(closed, "README.TXT"))], move: true) { Prompts = prompts });
            Assert.Empty(prompts.Errors);
            return prompts;
        }
        Assert.Equal(2, Rename().Denied.Count);
        Assert.Equal(["Readme.txt", "Tools"], Names(closed));
        Rename(ErrorChoice.AllAsAdministrator);
        Assert.Equal(["README.TXT", "tools"], Names(closed));
        Assert.Equal(["empty"], Names(directory));
        Assert.Equal("text", File.ReadAllText(file));
    }

    [Fact]
    public void Retry_starts_another_helper_when_one_is_gone()
    {
        if (Environment.IsPrivilegedProcess) return;
        string source = _temp.File(@"from\a.txt", "one"), closed = Close("closed");
        FakePrompts prompts = Answers(ErrorChoice.AsAdministrator);
        (prompts.LostHelpers, prompts.ErrorAnswer) = (2, ErrorChoice.Retry); // one before the copy begins, one during it
        Transfer(prompts, true, closed, source);
        Assert.Equal((1, 3, 1), (prompts.Denied.Count, prompts.Helpers, prompts.Errors.Count));
        Assert.Equal("one", File.ReadAllText(Path.Combine(closed, "a.txt")));
        Assert.False(File.Exists(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Moves_a_file_out_of_a_closed_directory_as_administrator(bool otherVolume)
    {
        if (Environment.IsPrivilegedProcess) return;
        string file = Fixed(@"closed\big.rar", "contents"), target = _temp.Dir("to");
        Close("closed");
        if (otherVolume && _temp.Network("to") is not { } network) return;
        string there = otherVolume ? _temp.Network("to")! : target;

        FakePrompts prompts = Answers();
        Assert.Equal(1, Transfer(prompts, true, there, file).Skipped);
        Assert.Equal([file], prompts.Denied);
        Assert.True(File.Exists(file));
        Assert.Empty(Names(target)); // asked before anything is copied, also to another drive

        prompts = Answers(ErrorChoice.AsAdministrator);
        Transfer(prompts, true, there, file);
        Assert.Equal((1, 0), (prompts.Denied.Count, prompts.Errors.Count));
        Assert.False(File.Exists(file));
        Assert.Equal("contents", File.ReadAllText(Path.Combine(target, "big.rar")));
    }

    /// <summary>In "C:\", a directory may be made by anybody but not renamed, and what is in it can be closed as well.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Moves_a_directory_out_of_a_closed_one_with_one_question(bool otherVolume)
    {
        if (Environment.IsPrivilegedProcess) return;
        string tree = _temp.Dir(@"closed\tree"), target = _temp.Dir("to");
        if (otherVolume && _temp.Network("to") is not { } network) return;
        string there = otherVolume ? _temp.Network("to")! : target;
        _temp.File(@"closed\tree\open.txt", "one");
        Fixed(@"closed\tree\sub\fixed.txt", "two");
        Close(@"closed\tree\sub");
        FixedDirectory(@"closed\tree");
        Close("closed");

        FakePrompts prompts = Answers();
        Transfer(prompts, true, there, tree);
        Assert.Equal([tree], prompts.Denied);
        Assert.Empty(Names(target)); // asked before anything is copied

        prompts = Answers(ErrorChoice.AsAdministrator);
        TransferOperation operation = Transfer(prompts, true, there, tree);
        Assert.Equal((1, 1, 0, 0), (prompts.Denied.Count, prompts.Helpers, prompts.Errors.Count, operation.Skipped));
        Assert.False(Directory.Exists(tree));
        Assert.Equal(("one", "two"), (File.ReadAllText(Path.Combine(target, @"tree\open.txt")), File.ReadAllText(Path.Combine(target, @"tree\sub\fixed.txt"))));
    }

    [Fact]
    public void Deletes_as_administrator_only_what_the_answer_was_meant_for()
    {
        if (Environment.IsPrivilegedProcess) return;
        string[] files = [.. "abcd".Select(c => Fixed($@"closed\{c}.txt", "x"))];
        Close("closed");
        FakePrompts Delete(params ErrorChoice[] answers)
        {
            FakePrompts prompts = Answers(answers);
            Run.Ok(new DeleteOperation([.. files.Where(File.Exists)], DeleteMode.Permanent) { Prompts = prompts });
            return prompts;
        }
        FakePrompts prompts = Delete(ErrorChoice.AsAdministrator);
        Assert.Equal((4, 1), (prompts.Denied.Count, prompts.Helpers));
        Assert.Equal(files[1..], files.Where(File.Exists));

        prompts = Delete(ErrorChoice.Skip, ErrorChoice.AllAsAdministrator);
        Assert.Equal((2, 1), (prompts.Denied.Count, prompts.Helpers));
        Assert.Equal([files[1]], files.Where(File.Exists));
    }

    [Fact]
    public void Deletes_a_directory_with_everything_in_it_after_one_question()
    {
        if (Environment.IsPrivilegedProcess) return;
        string tree = FixedDirectory(@"closed\tree"), file = Fixed(@"closed\tree\sub\a.txt", "x");
        Fixed(@"closed\tree\b.txt", "x");
        foreach (string directory in new[] { @"closed\tree\sub", @"closed\tree", "closed" }) Close(directory);
        FakePrompts prompts = Answers();
        Run.Ok(new DeleteOperation([tree], DeleteMode.Permanent) { Prompts = prompts });
        Assert.Equal([tree], prompts.Denied);
        Assert.True(File.Exists(file));

        prompts = Answers(ErrorChoice.AsAdministrator);
        DeleteOperation operation = Run.Ok(new DeleteOperation([tree], DeleteMode.Permanent) { Prompts = prompts });
        Assert.Equal((1, 1, 0), (prompts.Denied.Count, prompts.Helpers, operation.Skipped));
        Assert.Empty(Names(_temp["closed"]));
    }

    [Fact]
    public void Asks_again_when_the_user_refuses_in_the_window_of_Windows()
    {
        if (Environment.IsPrivilegedProcess) return;
        string[] files = [Fixed(@"closed\a.txt", "x"), Fixed(@"closed\b.txt", "x")];
        Close("closed");
        FakePrompts prompts = Answers(ErrorChoice.AllAsAdministrator, ErrorChoice.Skip, ErrorChoice.Skip);
        prompts.Grants.Enqueue(false);
        Run.Ok(new DeleteOperation(files, DeleteMode.Permanent) { Prompts = prompts });
        Assert.Equal((3, 0), (prompts.Denied.Count, prompts.Helpers));
        Assert.All(files, f => Assert.True(File.Exists(f)));
    }

    [Fact]
    public void What_cannot_go_to_the_recycle_bin_for_lack_of_rights_is_asked_about()
    {
        if (Environment.IsPrivilegedProcess) return;
        string file = Fixed(@"closed\a.txt", "x"), other = _temp.File(@"open\b.txt");
        Close("closed");
        FakePrompts prompts = Answers();
        Run.Ok(new DeleteOperation([file, other], DeleteMode.RecycleBin) { Prompts = prompts, Recycler = batch => { if (batch.Length > 0) throw new IOException("refused"); } });
        Assert.Equal([file], prompts.Denied);
        Assert.Contains(other, Assert.Single(prompts.Errors)); // here the rights are not the reason
    }

    /// <summary>The program itself as the helper, but without other rights: Windows is not asked for them here.</summary>
    [Fact]
    public void The_program_works_as_the_helper_without_a_window_and_ends_with_the_operation()
    {
        string file = _temp.File(@"real\a.txt");
        using var process = new System.Diagnostics.Process { StartInfo = new(Path.Combine(AppContext.BaseDirectory, "AlesteCommander.exe")) { UseShellExecute = false } };
        using (Administrator helper = Administrator.Start(pipe =>
        {
            process.StartInfo.Arguments = $"{Administrator.Argument} {pipe}";
            process.Start();
            return process.Id;
        }, default)!)
        {
            helper.Delete(file);
            Assert.True(Directory.Exists(helper.Stage(_temp["real"])));
            process.Refresh();
            Assert.Equal(0, process.MainWindowHandle);
        }
        Assert.True(process.WaitForExit(10_000));
        Assert.Equal(0, process.ExitCode);
        Assert.Empty(Names(_temp["real"]));
    }

    /// <summary>Between the question and the step, another program could put a link in the way of the administrator.</summary>
    [Fact]
    public void The_helper_follows_no_links_and_takes_only_copies_of_the_operation()
    {
        string file = _temp.File(@"real\a.txt"), link = _temp.Junction("link", _temp["real"]), foreign = _temp.File(@"other\b.txt");
        using Administrator helper = new FakePrompts().StartAdministrator(null!, default)!;
        Assert.Throws<IOException>(() => helper.Delete(Path.Combine(link, "a.txt")));
        Assert.Throws<IOException>(() => helper.Stage(link));
        Assert.Throws<IOException>(() => helper.CreateDirectory(Path.Combine(link, "new")));
        Assert.Throws<IOException>(() => helper.Delete(_temp["real"])); // not empty
        string stage = helper.Stage(_temp["real"]);
        Assert.Throws<IOException>(() => helper.Put(foreign, _temp[@"real\b.txt"], false));
        string copy = Path.Combine(stage, "a.txt");
        File.WriteAllText(copy, "copy");
        Assert.Throws<IOException>(() => helper.Put(copy, file, false)); // a file has come there meanwhile
        Assert.Throws<IOException>(() => helper.Put(copy, _temp[@"other\a.txt"], false));
        Assert.True(helper.IsThere && File.Exists(file) && File.Exists(foreign));
        helper.Delete(link);
        Assert.False(Directory.Exists(link));
        helper.Dispose();
        Assert.Equal(["a.txt"], Names(_temp["real"]));
    }

    /// <summary>The user may write into the temporary directory, and so may every program of the user.</summary>
    [Fact]
    public void A_link_in_place_of_the_temporary_directory_leads_the_helper_nowhere()
    {
        string foreign = _temp.File(@"other\b.txt", "foreign");
        _temp.Dir("real");
        using Administrator helper = new FakePrompts().StartAdministrator(null!, default)!;
        string stage = helper.Stage(_temp["real"]);
        Directory.Delete(stage);
        _temp.Junction(Path.GetRelativePath(_temp.Path, stage), _temp["other"]);
        Assert.Throws<IOException>(() => helper.Put(Path.Combine(stage, "b.txt"), _temp[@"real\b.txt"], false));
        helper.Dispose();
        Assert.Equal("foreign", File.ReadAllText(foreign));
        Assert.Empty(Names(_temp["real"])); // the link itself is gone
    }

    [Fact]
    public void Nobody_can_exchange_what_the_helper_works_with()
    {
        string file = _temp.File(@"real\stage\a.txt"), stage = _temp[@"real\stage"];
        using (Administrator.Hold(file, 0x00010000)) // the right to delete, which counts as using it
        {
            Assert.ThrowsAny<Exception>(() => File.Move(file, _temp["b.txt"]));
            Assert.ThrowsAny<Exception>(() => File.Delete(file));
            Assert.ThrowsAny<Exception>(() => Directory.Move(stage, _temp["stage"]));
            Assert.ThrowsAny<Exception>(() => Directory.Move(_temp["real"], _temp["unreal"]));
        }
        Directory.Move(stage, _temp["stage"]);
    }

    /// <summary>Needs the right to make symbolic links, which not every PC gives.</summary>
    [Fact]
    public void A_link_that_replaces_a_file_changes_nothing_behind_it()
    {
        if (Environment.IsPrivilegedProcess) return;
        string behind = _temp.File(@"far\a.txt", "behind"), old = _temp.File(@"closed\a.txt", "old"), link = _temp[@"from\a.txt"];
        _temp.Dir("from");
        try { File.CreateSymbolicLink(link, behind); } catch (IOException) { return; }
        File.SetCreationTimeUtc(old, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        DateTime created = File.GetCreationTimeUtc(behind);
        Transfer(Answers(ErrorChoice.AsAdministrator), false, CloseForReading("closed"), link);
        Assert.Equal((behind, "behind", created), (new FileInfo(old).LinkTarget, File.ReadAllText(old), File.GetCreationTimeUtc(behind)));
    }
}
