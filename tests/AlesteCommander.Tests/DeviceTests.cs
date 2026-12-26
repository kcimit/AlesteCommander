using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows.Controls;
using System.Windows.Input;
using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Core.Search;
using AlesteCommander.Dialogs;
using AlesteCommander.Panels;

namespace AlesteCommander.Tests;

/// <summary>A made-up phone that is connected until it is disposed. Its files have other ids with every connection, so that none can be carried over.</summary>
internal sealed class FakePhone : IDisposable
{
    public sealed class Node(string name, byte[]? data)
    {
        public string Name = name;
        public byte[]? Data = data;
        public DateTime? Modified = new(2026, 5, 4, 10, 20, 30, DateTimeKind.Utc);
        public bool IsHidden;
        public List<Node> Children = [];
    }

    private static readonly List<FakePhone> All = [];
    private readonly Func<Task<List<ShellFolder.Item>>> _items = Places.ThisPcItems;
    private readonly Func<string, CancellationToken, IDeviceConnection> _connect = DeviceList.Connect;

    public string Serial = Guid.NewGuid().ToString("N"), Mode = "4ee1", Label = "MTP USB Device";
    public string? Own = "Phone " + Guid.NewGuid().ToString("N")[..6];
    /// <summary>What stands in the address instead of the serial number, for a phone with USB debugging.</summary>
    public string? Made;
    public bool CanRename = true;
    /// <summary>Takes every connection and never answers.</summary>
    public bool IsSilent;
    public Node Root = new("", null);
    /// <summary>How many connections there are, how many there were, and how many directories were read.</summary>
    public int Open, Opened, Lists;
    /// <summary>Called for every directory that is read. May throw.</summary>
    public Action OnList = () => { };
    /// <summary>Windows tells what is under "This PC" only after this.</summary>
    public static Task Listed = Task.CompletedTask;
    private int _session;
    /// <summary>The connection that sends a file. As with a real phone, no other one gets an answer meanwhile.</summary>
    private Connection? _sender;

    /// <summary>Connections from before stay dead, also when the phone comes back.</summary>
    public bool IsConnected
    {
        get;
        set
        {
            if (!value) _session++;
            field = value;
        }
    } = true;
    /// <summary>Called before everything that changes the phone, and before each piece of data, with what it is and the name. May throw.</summary>
    public Action<string, string> Before = (_, _) => { };
    public readonly List<string> Changes = [];

    public FakePhone()
    {
        Root.Children.Add(new Node("Internal storage", null));
        lock (All) All.Add(this);
        Places.ThisPcItems = async () => { await Listed; lock (All) return [.. All.Where(p => p.IsConnected).Select(p => p.Shell)]; };
        DeviceList.Connect = (address, ct) =>
        {
            FakePhone phone;
            lock (All) phone = All.Find(p => p.IsConnected && p.Shell.Path.EndsWith(address)) ?? throw new IOException("No device has this address.");
            Interlocked.Increment(ref phone.Opened);
            if (phone.IsSilent) ct.WaitHandle.WaitOne();
            return new Connection(phone, ct);
        };
    }

    public void Dispose()
    {
        lock (All) All.Remove(this);
        (Places.ThisPcItems, DeviceList.Connect, Listed) = (_items, _connect, Task.CompletedTask);
        Assert.Equal(0, Open);
    }

    public ShellFolder.Item Shell => new(Label, $@"::{{20D04FE0-3AEA-1069-A2D8-08002B30309D}}\\\?\usb#vid_18d1&pid_{Mode}#{Made ?? Serial}#{{6ac27878-a6fa-4155-ba85-f98f491d4f33}}", false);
    public string Path => Places.ThisPc + @"\" + Own;
    public string this[string relative] => $@"{Path}\Internal storage" + (relative.Length > 0 ? @"\" + relative : "");
    private Node Storage => Root.Children[0];

    /// <summary>With slashes, because a name on a phone can contain a backslash.</summary>
    public Node Add(string path, string? text = null)
    {
        Node node = Storage;
        string[] names = path.Split('/');
        foreach (string name in names[..^1])
        {
            if (node.Children.Find(c => c.Name == name) is not { } next) node.Children.Add(next = new Node(name, null));
            node = next;
        }
        var added = new Node(names[^1], text is null ? null : Encoding.UTF8.GetBytes(text));
        node.Children.Add(added);
        return added;
    }

    /// <summary>All files with their contents, and the empty directories.</summary>
    public string Tree
    {
        get
        {
            return string.Join(" ", Of(Storage, "").Order(StringComparer.Ordinal));
            static IEnumerable<string> Of(Node node, string path) => node.Children.SelectMany(c =>
                c.Data is { } data ? [$"{path}{c.Name}={Encoding.UTF8.GetString(data)}"] : c.Children.Count == 0 ? [$"{path}{c.Name}/"] : Of(c, $"{path}{c.Name}/"));
        }
    }

    private void Change(string what, string name)
    {
        Before(what, name);
        // A real one gives no answer for half a minute then, and the connection is of no use after that.
        if (Encoding.UTF8.GetByteCount(name) > 255) { _session++; throw new IOException("The device does not answer any more."); }
        Changes.Add($"{what} {name}");
    }

    private sealed class Connection : IDeviceConnection
    {
        private readonly FakePhone _phone;
        private readonly CancellationToken _ct;
        private readonly Dictionary<string, Node> _nodes = [];
        private readonly string _prefix = Guid.NewGuid().ToString("N");
        private readonly int _session;

        public Connection(FakePhone phone, CancellationToken ct)
        {
            (_phone, _ct, _session) = (phone, ct, phone._session);
            Check();
            Interlocked.Increment(ref phone.Open);
        }

        public void Dispose() => Interlocked.Decrement(ref _phone.Open);

        private void Check()
        {
            _ct.ThrowIfCancellationRequested();
            if (!_phone.IsConnected || _phone._session != _session) throw new IOException("The device does not answer any more.");
            if (_phone._sender is { } sender && sender != this) throw new IOException("The device is busy with something else.");
        }

        private string IdOf(Node node)
        {
            if (_nodes.FirstOrDefault(n => n.Value == node).Key is { } known) return known;
            string id = $"{_prefix}:{_nodes.Count}";
            _nodes[id] = node;
            return id;
        }

        private Node NodeOf(string id) => _nodes.TryGetValue(id, out Node? node) ? node : throw new InvalidOperationException("This id is not from this connection.");
        private static Node? ParentOf(Node node, Node below) => below.Children.Contains(node) ? below : below.Children.Select(c => ParentOf(node, c)).FirstOrDefault(p => p is not null);
        private Node Parent(Node node) => ParentOf(node, _phone.Root) ?? throw new IOException("This is not on the device any more.");

        public string? Name { get { Check(); return _phone.Own; } }
        public string? Serial { get { Check(); return _phone.Serial; } }

        public IEnumerable<DeviceEntry> List(string? directory)
        {
            Check();
            Interlocked.Increment(ref _phone.Lists);
            _phone.OnList();
            foreach (Node node in (directory is null ? _phone.Root : NodeOf(directory)).Children.ToList())
            {
                Check();
                yield return Entry(node);
            }
        }

        private DeviceEntry Entry(Node node) => new(IdOf(node), node.Name, node.Data is null, node.Data?.Length ?? 0, node.Modified, node.IsHidden);

        public DeviceEntry? Get(string id)
        {
            Check();
            if (!_nodes.ContainsKey(id)) return new DeviceEntry(id, "another file", false, 1);
            return ParentOf(NodeOf(id), _phone.Root) is null ? null : Entry(NodeOf(id));
        }

        public Stream Read(string file) { Check(); return new Data(this, NodeOf(file)); }

        /// <summary>Gives three bytes at a time.</summary>
        private sealed class Data(Connection connection, Node node) : MemoryStream(node.Data!)
        {
            public override int Read(byte[] buffer, int offset, int count)
            {
                connection.Check();
                connection._phone.Before("read", node.Name);
                return base.Read(buffer, offset, Math.Min(count, 3));
            }

            public override int Read(Span<byte> buffer)
            {
                byte[] own = new byte[Math.Min(buffer.Length, 3)];
                int count = Read(own, 0, own.Length);
                own.AsSpan(0, count).CopyTo(buffer);
                return count;
            }
        }

        public string Write(string directory, string name, long size, DateTime? modifiedUtc, Func<byte[], int> read)
        {
            Check();
            _phone._sender = this;
            try { return Receive(directory, name, size, modifiedUtc, read); }
            finally { _phone._sender = null; }
        }

        private string Receive(string directory, string name, long size, DateTime? modifiedUtc, Func<byte[], int> read)
        {
            _phone.Change("write", name);
            using var data = new MemoryStream();
            byte[] buffer = new byte[4];
            for (int count; (count = read(buffer)) > 0;)
            {
                Check();
                data.Write(buffer, 0, count);
                _phone.Before("piece", name);
            }
            Assert.Equal(size, data.Length);
            var node = new Node(name, data.ToArray()) { Modified = modifiedUtc };
            NodeOf(directory).Children.Add(node);
            _phone.Before("written", name);
            return IdOf(node);
        }

        public string MakeDirectory(string directory, string name)
        {
            Check();
            _phone.Change("mkdir", name);
            var node = new Node(name, null);
            NodeOf(directory).Children.Add(node);
            return IdOf(node);
        }

        public void Rename(string id, string name)
        {
            Check();
            if (!_phone.CanRename) throw new IOException("The device cannot do this.");
            _phone.Change("rename", name);
            NodeOf(id).Name = name;
        }

        /// <summary>Like a real one, with everything in it. The program must not rely on being stopped.</summary>
        public void Delete(string id)
        {
            Check();
            Node node = NodeOf(id);
            _phone.Change("delete", node.Name);
            Parent(node).Children.Remove(node);
        }

        public long? FreeSpace(string storage) { Check(); return 123_000_000; }
    }
}

[Collection("ui")] // the made-up phones are there for the whole program
public sealed class DeviceTests : IDisposable
{
    private readonly FakePhone _phone = new();
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        _temp.Dispose();
        _phone.Dispose();
    }

    private static string Names(Listing listing) => string.Join(" ", listing.Items.Where(i => !i.IsParent).Select(i => i.Name).Order(StringComparer.Ordinal));
    private string Local(string relative) => string.Join(" ", Directory.EnumerateFileSystemEntries(_temp[relative], "*", SearchOption.AllDirectories).Where(f => File.Exists(f) || !Directory.EnumerateFileSystemEntries(f).Any())
        .Select(f => Path.GetRelativePath(_temp[relative], f).Replace('\\', '/') + (File.Exists(f) ? "=" + File.ReadAllText(f) : "/")).Order(StringComparer.Ordinal));

    private DeviceReadOperation Get(FakePrompts prompts, string target, bool move = false, ConflictChoice? policy = null, bool verify = false, params string[] files) =>
        new([.. files.Select(f => new TransferItem(_phone[f], PathUtil.Combine(_temp[target], DeviceReadOperation.SafeName(PathUtil.FileName(f)))))], move) { Prompts = prompts, Policy = policy, Verify = verify };

    private DeviceWriteOperation Put(FakePrompts prompts, string target, bool move = false, ConflictChoice? policy = null, bool verify = false, params string[] files) =>
        new([.. files.Select(f => new TransferItem(_temp[f], PathUtil.Combine(_phone[target], Path.GetFileName(f))))], move) { Prompts = prompts, Policy = policy, Verify = verify };

    /// <summary>So many letters with two bytes each, and the ending.</summary>
    private static string Long(int letters, string ending) => new string('ж', letters) + ending;

    [Fact]
    public void Names_that_are_too_long_for_the_phone_are_never_sent()
    {
        string fits = Long(125, "1.mp3"), first = Long(126, "1.mp3"), second = Long(126, "2.mp3"), shorter = Long(125, ".mp3"), other = Long(123, " (2).mp3");
        Assert.Equal((255, 257, 254, 254), (LongNames.Bytes(fits), LongNames.Bytes(first), LongNames.Bytes(shorter), LongNames.Bytes(other)));
        string directory = Long(130, "");
        void Fill()
        {
            foreach (string name in new[] { fits, first, second, "z.txt" }) _temp.File($@"src\{name}", name[^5..]);
            _temp.File($@"src\{directory}\in.txt", "in");
        }
        Fill();

        // The others are copied, and nobody is asked about "Skip all" a second time.
        var prompts = new FakePrompts { LongNameAnswer = LongNameChoice.SkipAll };
        DeviceWriteOperation operation = Run.Ok(Put(prompts, "Skipped", files: ["src"]));
        Assert.Equal($"Skipped/src/z.txt=z.txt Skipped/src/{fits}=1.mp3", _phone.Tree);
        Assert.Contains("it has 2", Assert.Single(prompts.Errors));
        Assert.Contains("255 are possible", prompts.Errors[0]);
        Assert.Equal((3, 0), (operation.Skipped, operation.LeftBehind.Count));

        // Names that only differ at the end stay different.
        prompts = new FakePrompts { LongNameAnswer = LongNameChoice.ShortenAll };
        Run.Ok(Put(prompts, "Short", files: ["src"]));
        Assert.Single(prompts.Errors);
        string[] copies = [.. _phone.Tree.Split(' ').Where(p => p.StartsWith("Short/"))];
        Assert.Contains($"Short/src/{shorter}=1.mp3", copies);
        Assert.Contains($"Short/src/{Long(127, "")}/in.txt=in", copies);
        Assert.Contains($"{Long(123, "")} (2).mp3=2.mp3", _phone.Tree);
        Assert.Equal(0, prompts.Conflicts);

        // Once more: they are found again, so nothing comes twice. But "Overwrite all" was not meant for what can be the copy of another file.
        string before = _phone.Tree;
        prompts.ConflictAnswer = ConflictChoice.OverwriteAll;
        Run.Ok(Put(prompts, "Short", policy: ConflictChoice.OverwriteAll, files: ["src"]));
        Assert.Equal(before, _phone.Tree);
        Assert.Contains("shortened", Assert.Single(prompts.Notes));
        prompts = new FakePrompts { LongNameAnswer = LongNameChoice.ShortenAll, ConflictAnswer = ConflictChoice.Skip };
        _temp.File($@"other\{Long(130, "x")}\in.txt", "of another directory");
        Run.Ok(Put(prompts, "Short/src".Replace('/', '\\'), move: true, policy: ConflictChoice.OverwriteAll, files: [$@"src\{second}", $@"other\{Long(130, "x")}"]));
        Assert.Equal((2, before), (prompts.Conflicts, _phone.Tree));
        Assert.True(File.Exists(_temp[$@"src\{second}"]) && File.Exists(_temp[$@"other\{Long(130, "x")}\in.txt"]));

        // Moving leaves what was skipped, and the directories around it.
        Run.Ok(Put(new FakePrompts { LongNameAnswer = LongNameChoice.Skip }, "Moved", move: true, files: ["src"]));
        Assert.Equal(new[] { first, second, directory }.Order(), Directory.EnumerateFileSystemEntries(_temp["src"]).Select(e => Path.GetFileName(e)!).Order());
        Fill();
        operation = Put(new FakePrompts(), "Cancelled", files: ["src"]);
        operation.Run();
        Assert.Equal(OperationState.Cancelled, operation.State);
        Assert.DoesNotContain(_phone.Changes, c => c[(c.IndexOf(' ') + 1)..] is var name && LongNames.IsTooLong(name));
    }

    [Fact]
    public void A_new_name_can_be_too_long_as_well()
    {
        string name = Long(125, ".mp3");
        _temp.File(name, "new");
        _phone.Add(name, "old");
        // The number would not fit any more.
        Run.Ok(Put(new FakePrompts { ConflictAnswer = ConflictChoice.RenameAll }, "", files: [name]));
        Assert.Equal(new[] { $"{name}=old", $"{Long(123, "")} (2).mp3=new" }.Order(), Contents());
        Run.Ok(Put(new FakePrompts { ConflictAnswer = ConflictChoice.RenameAll }, "", files: [name]));
        Assert.Contains($"{Long(123, "")} (3).mp3=new", Contents());

        // A name that the user has typed.
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Rename, NewName = Long(140, ".txt"), LongNameAnswer = LongNameChoice.Shorten };
        Run.Ok(Put(prompts, "", files: [name]));
        Assert.Contains($"{Long(125, ".txt")}=new", Contents());
        Assert.Single(prompts.Shorter);

        // The answer is an error for whoever makes directories without an operation, and the phone never gets the name.
        int changes = _phone.Changes.Count;
        Assert.Contains("too long for a phone", Assert.Throws<IOException>(() => DeviceFiles.MakeDirectories(_phone[""], [Long(128, "")])).Message);
        Assert.Equal(changes, _phone.Changes.Count);

        IEnumerable<string> Contents() => ListingService.List(_phone[""]).Items.Where(i => !i.IsParent).Select(i => $"{i.Name}={(i.Length == 3 ? _phone.Tree.Contains(i.Name + "=old") ? "old" : "new" : "?")}").Order();
    }

    [Fact]
    public async Task A_listing_gets_its_turn_between_two_files()
    {
        _phone.Add("Music/old.mp3", "0");
        var turns = DeviceTurns.Of(_phone.Shell.Path[_phone.Shell.Path.LastIndexOf(@"\\?\", StringComparison.Ordinal)..]);
        var events = new List<string>();
        Task<Listing> listing = null!;
        using var cancel = new CancellationTokenSource();
        Task<Listing> cancelled = null!;
        _phone.Before = (what, name) =>
        {
            if (what != "write") return;
            events.Add(name);
            if (name != "1.mp3") return;
            // Both come while the first file is sent. One has to wait, and the other one gives up.
            cancelled = Task.Run(() => ListingService.List(_phone["Music"], cancel.Token));
            Assert.True(SpinWait.SpinUntil(() => turns.Waiting == 1, 5000));
            listing = Task.Run(() => ListingService.List(_phone["Music"]));
            Assert.True(SpinWait.SpinUntil(() => turns.Waiting == 2, 5000));
            cancel.Cancel();
            Assert.True(SpinWait.SpinUntil(() => turns.Waiting == 1, 5000));
            _phone.OnList = () => events.Add("list");
        };
        string[] files = ["1.mp3", "2.mp3", "3.mp3"];
        var copy = new DeviceWriteOperation([.. files.Select(f => new TransferItem(_temp.File(f, "new"), _phone[@"Music\" + f]))], move: false) { Prompts = new FakePrompts() };
        await Task.Run(copy.Run);
        Assert.Null(copy.Error);
        Assert.Equal(0, copy.Skipped);
        // It asks several times on its way, and no file comes in between.
        Assert.Matches("^1.mp3( list){3,} 2.mp3 3.mp3$", string.Join(" ", events));
        Assert.Equal(["1.mp3", "old.mp3"], (await listing).Items.Where(i => !i.IsParent).Select(i => i.Name).Order());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(0, turns.Waiting);
    }

    [Fact]
    public void Directories_of_a_phone_are_listed_like_others()
    {
        _phone.Add("DCIM/a.jpg", "12345");
        _phone.Add("DCIM/Sub/b.jpg", "123");
        _phone.Add(@"DCIM/odd\name?.jpg", "1").IsHidden = true;
        _phone.Root.Children.Add(new FakePhone.Node("SD card", null));

        Listing pc = ListingService.List(Places.ThisPc);
        FileItem entry = pc.Items.Single(i => i.FullPath == _phone.Path);
        Assert.Equal((_phone.Own, true, _phone.Shell.Path), (entry.Name, entry.IsDirectory, entry.Icon));
        Listing top = ListingService.List(entry.FullPath);
        Assert.Equal(("Internal storage SD card", LocationKind.Device, (long?)null), (Names(top), top.Kind, top.FreeSpace));
        Assert.Equal(Places.ThisPc, top.Items.Single(i => i.IsParent).FullPath);

        Listing photos = ListingService.List(_phone["dcim"] + @"\");
        Assert.Equal(("Sub a.jpg odd_name?.jpg", 123_000_000L), (Names(photos), photos.FreeSpace!.Value));
        Assert.Equal(_phone[""], photos.Items.Single(i => i.IsParent).FullPath);
        FileItem photo = photos.Items.Single(i => i.Name == "a.jpg");
        Assert.Equal((5L, new DateTime(2026, 5, 4, 10, 20, 30, DateTimeKind.Utc).Ticks, false), (photo.Length, photo.ModifiedUtcTicks, photo.IsHidden));
        Assert.NotNull(photo.InnerPath); // so nothing takes it for a file on a drive
        Assert.True(photos.Items.Single(i => i.Name.StartsWith("odd")).IsHidden);
        Assert.Equal((9L, 3, 2), ListingService.Measure(_phone[""], default));

        Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(_phone[@"DCIM\none"]));
        Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(_phone[@"DCIM\a.jpg"]));
        _phone.Add("DCIM/A.JPG", "x");
        Assert.Equal(4, ListingService.List(_phone["DCIM"]).Items.Count(i => !i.IsParent));
        _phone.Root.Children.Clear(); // locked
        Assert.Contains("unlock it", Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(_phone.Path)).Message);
        Assert.Throws<OperationCanceledException>(() => ListingService.List(_phone.Path, new CancellationToken(true)));
    }

    [Fact]
    public void A_path_never_leads_to_another_phone()
    {
        _phone.Add("one.txt", "1");
        string path = _phone.Path;
        Assert.Equal("one.txt", Names(ListingService.List(_phone[""])));
        // Another use of the cable gives it another address, and Windows learns its name.
        (_phone.Mode, _phone.Label) = ("4ee5", _phone.Own!);
        Assert.Equal("one.txt", Names(ListingService.List(_phone[""])));

        using var twin = new FakePhone { Own = _phone.Own };
        twin.Add("two.txt", "2");
        Assert.Equal([path, path + " (2)"], ListingService.List(Places.ThisPc).Items.Where(i => i.FullPath.StartsWith(path)).Select(i => i.FullPath));
        Assert.Equal("two.txt", Names(ListingService.List(path + @" (2)\Internal storage")));
        _phone.IsConnected = false;
        Assert.Contains($"{_phone.Own} is not connected.", Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(path)).Message);
        Assert.Equal("two.txt", Names(ListingService.List(path + @" (2)\Internal storage")));

        // Nor by the name that Windows shows for both.
        twin.Label = _phone.Own!;
        Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(path));

        // One that does not tell its name has that from Windows. It can be opened by that later as well.
        using var silent = new FakePhone { Own = null, Label = "Camera " + Guid.NewGuid().ToString("N")[..6] };
        string label = PathUtil.Combine(Places.ThisPc, silent.Label);
        Assert.Contains(ListingService.List(Places.ThisPc).Items, i => i.FullPath == label);
        silent.Own = "Own " + silent.Label;
        Assert.Contains(ListingService.List(Places.ThisPc).Items, i => i.FullPath == PathUtil.Combine(Places.ThisPc, silent.Own));
        Assert.Equal("Internal storage", Names(ListingService.List(label)));
    }

    [Fact]
    public void A_phone_whose_address_changes_is_known_by_the_serial_number_that_it_tells()
    {
        _phone.Made = "7&1a2b&0&0000";
        _phone.Add("one.txt", "1");
        string Phones() => string.Join(" ", ListingService.List(Places.ThisPc).Items.Where(i => i.Icon?.Contains("usb#") == true).Select(i => i.Name));
        Assert.Equal(_phone.Own, Phones());
        (_phone.Made, _phone.Mode, _phone.Label) = ("7&9f9f&0&0000", "4ee2", "Something else");
        Assert.Equal("one.txt", Names(ListingService.List(_phone[""])));
        Assert.Equal(_phone.Own, Phones());

        // Windows gives the same address to another one.
        _phone.IsConnected = false;
        using var other = new FakePhone { Made = _phone.Made, Mode = _phone.Mode };
        Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(_phone[""]));
        Assert.Equal(other.Own, Phones());
        Assert.Equal("Internal storage", Names(ListingService.List(other.Path)));
        Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(_phone[""]));
    }

    [Fact]
    public async Task Others_that_are_slow_do_not_hold_up_a_phone()
    {
        TimeSpan patience = DeviceList.Patience;
        DeviceList.Patience = TimeSpan.FromMilliseconds(200);
        try
        {
            using var silent = new FakePhone { IsSilent = true, Label = "Camera " + Guid.NewGuid().ToString("N")[..6] };
            Assert.Contains(ListingService.List(Places.ThisPc).Items, i => i.Name == silent.Label);
            Assert.Equal(1, silent.Opened);
            ListingService.List(Places.ThisPc);
            ListingService.List(_phone[""]);
            Assert.Equal(1, silent.Opened);

            // A drive has to wake up before Windows lists anything. The phone is where it was, and whether another one is there is not known yet.
            var listed = new TaskCompletionSource();
            FakePhone.Listed = listed.Task;
            Assert.Empty(Names(ListingService.List(_phone[""])));
            using var late = new FakePhone();
            Task<Listing> waiting = Task.Run(() => ListingService.List(late.Path));
            await Task.Delay(400);
            Assert.False(waiting.IsCompleted);
            listed.SetResult();
            Assert.Equal("Internal storage", Names(await waiting));
        }
        finally { DeviceList.Patience = patience; }
    }

    [Fact]
    public void Storages_and_files_of_one_name_are_not_taken_for_each_other()
    {
        _phone.Root.Children.Clear();
        foreach (string file in new[] { "first", "second" }) _phone.Root.Children.Add(new FakePhone.Node("Card", null) { Children = [new FakePhone.Node(file, [1])] });
        _phone.Root.Children.Add(new FakePhone.Node("card (1)", null));
        Assert.Equal("Card (2) Card (3) card (1)", Names(ListingService.List(_phone.Path)));
        Assert.Equal(("first", "second"), (Names(ListingService.List(_phone.Path + @"\Card (2)")), Names(ListingService.List(_phone.Path + @"\Card (3)"))));
        Assert.Throws<DirectoryNotFoundException>(() => ListingService.List(_phone.Path + @"\Card"));

        _phone.Root.Children = [new FakePhone.Node("Internal storage", null)];
        _phone.Add(@"a\b.jpg", "1");
        _phone.Add("a_b.jpg", "2");
        _phone.Add("README", "3");
        _phone.Add("readme", "4");
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        Run.Ok(new DeviceDeleteOperation([_phone["a_b.jpg"], _phone["readme"]]) { Prompts = prompts });
        Assert.Contains("several times", Assert.Single(prompts.Errors));
        Assert.Equal(@"README=3 a\b.jpg=1 a_b.jpg=2", _phone.Tree);
    }

    [Fact]
    public void A_directory_is_read_once_for_all_files_in_it()
    {
        string[] files = [.. Enumerable.Range(1, 30).Select(i => $"DCIM/Camera/{i}.jpg")];
        foreach (string file in files) _phone.Add(file, file);
        Run.Ok(Get(new FakePrompts(), "x", move: true, files: [.. files.Select(f => f.Replace('/', '\\'))]));
        Assert.Equal((30, "DCIM/Camera/"), (Directory.GetFiles(_temp["x"]).Length, _phone.Tree));
        Assert.Equal(4, _phone.Lists);
    }

    [Fact]
    public void Retry_goes_on_when_the_phone_is_connected_again()
    {
        FakePrompts Again() => new() { ErrorAnswer = ErrorChoice.Retry, ConflictAnswer = ConflictChoice.Overwrite, BeforeAnswer = () => { _phone.IsConnected = true; _phone.Before = (_, _) => { }; } };
        void PullOut(string moment, string name) => _phone.Before = (what, file) => { if (what == moment && file.EndsWith(name)) _phone.IsConnected = false; };
        _phone.Add("m/a.txt", "aaaaaa");
        _phone.Add("m/b.txt", "bbbbbb");
        _phone.Add("m/sub/c.txt", "cccccc");
        PullOut("read", "b.txt");
        FakePrompts prompts = Again();
        Run.Ok(Get(prompts, "x", move: true, files: ["m"]));
        Assert.Equal(("m/a.txt=aaaaaa m/b.txt=bbbbbb m/sub/c.txt=cccccc", "", 1), (Local("x"), _phone.Tree, prompts.Errors.Count));

        // The beginning of the copy stays on the phone, and is replaced by the whole one.
        _phone.Before = (what, name) =>
        {
            if (what != "piece" || name != "b.txt") return;
            _phone.Add("m/b.txt", "bbb");
            _phone.IsConnected = false;
        };
        prompts = Again();
        Run.Ok(Put(prompts, "", move: true, files: [@"x\m"]));
        Assert.Equal(("m/a.txt=aaaaaa m/b.txt=bbbbbb m/sub/c.txt=cccccc", "", 1, 0), (_phone.Tree, Local("x"), prompts.Errors.Count, prompts.Conflicts));

        // An old file, and one that somebody else has put there meanwhile.
        _temp.File("a.txt", "new contents");
        _temp.File("z.txt", "z");
        _phone.Add("a.txt", "old");
        PullOut("piece", ".txt");
        prompts = Again();
        DeviceWriteOperation operation = Run.Ok(Put(prompts, "", files: ["a.txt"]));
        Assert.Contains("a.txt=new contents m/a.txt", _phone.Tree);
        Assert.Equal((1, 1, 0), (prompts.Errors.Count, prompts.Conflicts, operation.LeftBehind.Count));
        PullOut("piece", "z.txt");
        prompts = Again();
        prompts.BeforeAnswer += () => { prompts.ErrorAnswer = prompts.Errors.Count == 1 ? ErrorChoice.Retry : ErrorChoice.Skip; _phone.Root.Children[0].Children.RemoveAll(c => c.Name == "z.txt"); _phone.Add("z.txt", "somebody else"); };
        Run.Ok(Put(prompts, "", files: ["z.txt"]));
        Assert.Contains("z.txt=somebody else", _phone.Tree);
        Assert.Contains("has come to the device meanwhile", prompts.Errors[^1]);
    }

    [Fact]
    public void Files_without_a_date_are_not_taken_for_older_ones()
    {
        _phone.Add("a.txt", "from the phone").Modified = null;
        _phone.Add("b.txt", "from the phone").Modified = null;
        _temp.File(@"x\a.txt", "a"); _temp.File(@"x\b.txt", "b");
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.SkipAll };
        Run.Ok(Get(prompts, "x", policy: ConflictChoice.OverwriteOlder, files: ["a.txt", "b.txt"]));
        Assert.Equal(("a.txt=a b.txt=b", 1), (Local("x"), prompts.Conflicts));
        Assert.Contains("nobody knows which one is older", prompts.Notes[0]);
        prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Overwrite };
        Run.Ok(Put(prompts, "", policy: ConflictChoice.OverwriteOlder, files: [@"x\a.txt", @"x\b.txt"]));
        Assert.Equal(("a.txt=a b.txt=b", 2), (_phone.Tree, prompts.Conflicts));
        // The same as the answer: it is asked once more, with the note, and says nothing about the date then either.
        _phone.Root.Children[0].Children.Clear();
        _phone.Add("a.txt", "old").Modified = null;
        prompts = new FakePrompts { ConflictAnswer = ConflictChoice.OverwriteOlder };
        Run.Ok(Put(prompts, "", files: [@"x\a.txt"]));
        Assert.Equal(("a.txt=old", 2), (_phone.Tree, prompts.Conflicts));
    }

    [Fact]
    public void An_old_file_keeps_what_belongs_to_it()
    {
        _phone.Add("a.txt", "new contents");
        string old = _temp.File(@"x\a.txt", "old");
        var made = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        File.SetCreationTimeUtc(old, made);
        bool compressed = TransferOperation.Compress(old);
        FileSecurity rights = new FileInfo(old).GetAccessControl(AccessControlSections.Access);
        rights.SetAccessRuleProtection(true, false);
        rights.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(old).SetAccessControl(rights);
        string Rights() => new FileInfo(old).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        string before = Rights();
        Run.Ok(Get(new FakePrompts(), "x", policy: ConflictChoice.OverwriteAll, files: ["a.txt"]));
        Assert.Equal(("a.txt=new contents", before, made, compressed), (Local("x"), Rights(), File.GetCreationTimeUtc(old), File.GetAttributes(old).HasFlag(FileAttributes.Compressed)));
        Assert.Equal(new DateTime(2026, 5, 4, 10, 20, 30, DateTimeKind.Utc), File.GetLastWriteTimeUtc(old));

        // Whoever agrees to everything has not agreed to a file that is not encrypted any more.
        DeviceReadOperation operation = Get(new FakePrompts(), "x", files: ["a.txt"]);
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Skip };
        var conflicts = new Conflicts(operation, prompts, ConflictChoice.OverwriteAll, path => path == _temp[@"x\a.txt"] ? new FileItem { Name = "a.txt", FullPath = path, Attributes = FileAttributes.Encrypted } : null);
        Assert.False(conflicts.Resolve(new FileItem { Name = "a.txt", FullPath = _phone["a.txt"] }, ref old, out _));
        Assert.Contains("encrypted", Assert.Single(prompts.Notes));
    }

    [Fact]
    public void Files_come_from_the_phone_with_their_dates_and_names_for_Windows()
    {
        _phone.Add("DCIM/a.jpg", "first picture");
        _phone.Add("DCIM/a:b", "colon");
        _phone.Add("DCIM/a?b", "question");
        _phone.Add("DCIM/README", "upper");
        _phone.Add("DCIM/readme", "lower");
        _phone.Add("DCIM/empty.txt", "");
        _phone.Add("DCIM/Nothing");
        _phone.Add("nul", "device");
        DeviceReadOperation operation = Run.Ok(Get(new FakePrompts(), "x", verify: true, files: ["DCIM", "nul"]));
        Assert.Equal("DCIM/Nothing/ DCIM/README=upper DCIM/a.jpg=first picture DCIM/a_b (2)=question DCIM/a_b=colon DCIM/empty.txt= DCIM/readme (2)=lower _nul=device", Local("x"));
        Assert.Equal(new DateTime(2026, 5, 4, 10, 20, 30, DateTimeKind.Utc), File.GetLastWriteTimeUtc(_temp[@"x\DCIM\a.jpg"]));
        Assert.Equal(new DateTime(2026, 5, 4, 10, 20, 30, DateTimeKind.Utc), Directory.GetLastWriteTimeUtc(_temp[@"x\DCIM"]));
        Assert.Equal((7, 7, operation.BytesTotal), (operation.FilesDone, operation.FilesTotal, operation.BytesDone));
        Assert.Equal(_temp[@"x\_nul"], operation.FileOf(_phone["nul"]));
        Assert.Empty(_phone.Changes);
    }

    [Fact]
    public void An_old_file_stays_until_the_new_one_has_come()
    {
        _phone.Add("a.txt", "new contents");
        _phone.Add("b.txt", "b");
        string old = _temp.File(@"x\a.txt", "old");
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Skip };
        Run.Ok(Get(prompts, "x", files: ["a.txt"]));
        Assert.Equal(("a.txt=old", 1), (Local("x"), prompts.Conflicts));

        // The phone is taken away in the middle.
        int pieces = 0;
        _phone.Before = (what, _) => { if (what == "read" && ++pieces == 3) throw new IOException("gone"); };
        prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Overwrite, ErrorAnswer = ErrorChoice.Skip };
        Run.Ok(Get(prompts, "x", files: ["a.txt"]));
        Assert.Equal(("a.txt=old", 1), (Local("x"), prompts.Errors.Count));

        DeviceReadOperation cancelled = null!;
        _phone.Before = (_, _) => cancelled.Cancel();
        cancelled = Get(prompts, "x", policy: ConflictChoice.OverwriteAll, files: ["a.txt", "b.txt"]);
        cancelled.Run();
        Assert.Equal((OperationState.Cancelled, "a.txt=old"), (cancelled.State, Local("x")));

        _phone.Before = (_, _) => { };
        File.SetAttributes(old, FileAttributes.ReadOnly);
        File.SetLastWriteTimeUtc(_temp.File(@"y\a.txt", "newer"), new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        Run.Ok(Get(prompts, "x", policy: ConflictChoice.OverwriteAll, files: ["a.txt"]));
        Run.Ok(Get(prompts, "y", policy: ConflictChoice.OverwriteOlder, files: ["a.txt"]));
        Run.Ok(Get(prompts, "y", policy: ConflictChoice.RenameAll, files: ["a.txt"]));
        Assert.Equal(("a.txt=new contents", "a (2).txt=new contents a.txt=newer"), (Local("x"), Local("y")));

        _temp.File(@"size\a.txt", "NEW CONTENTS"); _temp.File(@"size\b.txt", "longer");
        Run.Ok(Get(prompts, "size", policy: ConflictChoice.OverwriteOtherSize, files: ["a.txt", "b.txt"]));
        Assert.Equal("a.txt=NEW CONTENTS b.txt=b", Local("size"));

        // Two of one name from a search, or by a mask: the second one is asked about, whatever was said before.
        prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Skip };
        Run.Ok(new DeviceReadOperation([new(_phone["a.txt"], _temp[@"z\c.txt"]), new(_phone["b.txt"], _temp[@"z\c.txt"])], false) { Prompts = prompts, Policy = ConflictChoice.OverwriteAll });
        Assert.Equal(("c.txt=new contents", 1), (Local("z"), prompts.Conflicts));
        Assert.Contains("itself has just put it there", prompts.Notes[0]);
        _temp.Dir(@"d\a.txt");
        prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        Run.Ok(Get(prompts, "d", files: ["a.txt"]));
        Assert.Contains("A directory with the name of the file exists", Assert.Single(prompts.Errors));
    }

    [Fact]
    public void Moving_deletes_only_what_has_arrived_and_was_not_changed()
    {
        _phone.Add("m/a.txt", "aaaaaa");
        _phone.Add("m/changed.txt", "before");
        _phone.Add("m/sub/s.txt", "s");
        _phone.Add("m/late/l.txt", "l");
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        _phone.Before = (what, name) =>
        {
            FakePhone.Node m = _phone.Root.Children[0].Children[0];
            if (what == "read" && name == "changed.txt") m.Children.Find(c => c.Name == name)!.Data = "after!"u8.ToArray();
            if (what == "read" && name == "changed.txt") m.Children.Find(c => c.Name == name)!.Modified = DateTime.UtcNow;
            if (what == "delete" && name == "l.txt") _phone.Add("m/late/new.txt", "just taken");
        };
        Run.Ok(Get(prompts, "x", move: true, files: ["m"]));
        Assert.Equal("m/a.txt=aaaaaa m/changed.txt=before m/late/l.txt=l m/sub/s.txt=s", Local("x"));
        Assert.Equal("m/changed.txt=after! m/late/new.txt=just taken", _phone.Tree);
        Assert.Equal(2, prompts.Errors.Count);
        Assert.Contains("was changed on the device", prompts.Errors[0] + prompts.Errors[1]);

        // "Retry" after a failed deletion does not copy again.
        _phone.Before = (_, _) => { };
        _phone.Add("r.txt", "r");
        int reads = 0, tries = 0;
        _phone.Before = (what, _) => { if (what == "read") reads++; if (what == "delete" && ++tries == 1) throw new IOException("busy"); };
        prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Retry };
        Run.Ok(Get(prompts, "r", move: true, files: ["r.txt"]));
        Assert.Equal((2, 2, "r.txt=r"), (reads, tries, Local("r")));
        Assert.DoesNotContain("r.txt", _phone.Tree);

        DeviceReadOperation storage = new([new(_phone[""], _temp["s"])], true) { Prompts = prompts };
        storage.Run();
        Assert.Contains("whole storage", storage.Error!.Message);
    }

    [Fact]
    public void Verifying_finds_a_copy_that_is_not_the_same()
    {
        FakePhone.Node node = _phone.Add("a.txt", "good contents");
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        int reads = 0;
        _phone.Before = (what, _) => { if (what == "read" && ++reads == 6) node.Data![0]++; }; // after the first pass
        Run.Ok(Get(prompts, "x", move: true, verify: true, files: ["a.txt"]));
        Assert.Contains("not the same", Assert.Single(prompts.Errors));
        Assert.Equal(("", "a.txt=hood contents"), (Local("x"), _phone.Tree));

        _phone.Root.Children[0].Children.Clear();
        _temp.File(@"up\b.txt", "0123456789");
        _phone.Before = (what, _) => { if (what == "written") _phone.Root.Children[0].Children[0].Data![9]++; };
        prompts.Errors.Clear();
        Run.Ok(Put(prompts, "", move: true, verify: true, files: [@"up\b.txt"]));
        Assert.Contains("not the same", Assert.Single(prompts.Errors));
        Assert.Equal(("b.txt=0123456789", ""), (Local("up"), _phone.Tree));
        _phone.Before = (_, _) => { };
        DeviceWriteOperation good = Run.Ok(Put(prompts, "", verify: true, files: [@"up\b.txt"]));
        Assert.Equal(("b.txt=0123456789", 20L, 20L), (_phone.Tree, good.BytesDone, good.BytesTotal));
    }

    [Fact]
    public void A_bad_copy_that_stays_on_the_phone_is_named()
    {
        _temp.File("a.txt", "0123456789");
        void Spoil(Func<bool> mayDelete) => _phone.Before = (what, name) =>
        {
            if (what == "written") _phone.Root.Children[0].Children.Find(c => c.Name == name)!.Data![9]++;
            if (what == "delete" && !mayDelete()) throw new IOException("no");
        };
        Spoil(() => false);
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        DeviceWriteOperation operation = Run.Ok(Put(prompts, "", verify: true, files: ["a.txt"]));
        Assert.Contains("is still on the device: " + _phone["a.txt"], Assert.Single(prompts.Errors));
        Assert.Equal(("a.txt=012345678:", _phone["a.txt"]), (_phone.Tree, Assert.Single(operation.LeftBehind)));

        // The second try goes well, at the end of the operation. With an old file, the copy has another name.
        foreach (string? old in new[] { null, "old" })
        {
            _phone.Before = (_, _) => { };
            _phone.Root.Children[0].Children.Clear();
            if (old is not null) _phone.Add("a.txt", old);
            int tries = 0;
            Spoil(() => ++tries > 1);
            operation = Run.Ok(Put(prompts, "", policy: ConflictChoice.OverwriteAll, verify: true, files: ["a.txt"]));
            Assert.Equal((old is null ? "" : "a.txt=old", 0, 2), (_phone.Tree, operation.LeftBehind.Count, tries));
        }

        // Somebody else has put a file there with this name meanwhile: that one stays.
        _phone.Before = (_, _) => { };
        _phone.Root.Children[0].Children.Clear();
        bool isAsked = false;
        Spoil(() => isAsked);
        prompts.BeforeAnswer = () => { isAsked = true; _phone.Root.Children[0].Children.Clear(); _phone.Add("a.txt", "another file"); };
        operation = Run.Ok(Put(prompts, "", verify: true, files: ["a.txt"]));
        Assert.Equal("a.txt=another file", _phone.Tree);

        // A cancelled copy that cannot be deleted.
        _phone.Before = (_, _) => { };
        _phone.Root.Children[0].Children.Clear();
        operation = Put(new FakePrompts(), "", verify: true, files: ["a.txt"]);
        _phone.Before = (what, _) => { if (what == "read") operation.Cancel(); if (what == "delete") throw new IOException("no"); };
        operation.Run();
        Assert.Equal((OperationState.Cancelled, _phone["a.txt"]), (operation.State, Assert.Single(operation.LeftBehind)));
    }

    [Fact]
    public void Retry_after_replacing_has_failed_does_not_send_the_file_again()
    {
        _temp.File("a.txt", "new contents");
        foreach (var (what, first) in new[] { ("delete", 1), ("rename", 2) })
        {
            _phone.Before = (_, _) => { };
            _phone.Root.Children[0].Children.Clear();
            _phone.Changes.Clear();
            _phone.Add("a.txt", "old");
            int tries = 0;
            // The old one cannot be deleted; or it has another name already, and then nothing can be renamed any more.
            _phone.Before = (change, _) => { if (change == what && ++tries >= first) throw new IOException("no"); };
            var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Retry, ConflictAnswer = ConflictChoice.Overwrite };
            prompts.BeforeAnswer = () => { if (prompts.Errors.Count == 2) _phone.Before = (_, _) => { }; };
            DeviceWriteOperation operation = Run.Ok(Put(prompts, "", move: true, files: ["a.txt"]));
            Assert.Equal(("a.txt=new contents", 2, 1, 0), (_phone.Tree, prompts.Errors.Count, _phone.Changes.Count(c => c.StartsWith("write")), operation.LeftBehind.Count));
            Assert.False(File.Exists(_temp["a.txt"]));
            _temp.File("a.txt", "new contents");
        }
    }

    [Fact]
    public void Copies_are_compared_to_the_last_byte()
    {
        foreach (int size in new[] { 0, 1, (1 << 20) - 1, 1 << 20, (1 << 20) + 1 })
        {
            byte[] data = new byte[size];
            new Random(size).NextBytes(data);
            File.WriteAllBytes(_temp["f"], data);
            Assert.True(CopyCheck.IsSame(new MemoryStream(data), _temp["f"], _ => { }), size.ToString());
            Assert.False(CopyCheck.IsSame(new MemoryStream([.. data, 0]), _temp["f"], _ => { }), size + " longer");
            if (size == 0) continue;
            Assert.False(CopyCheck.IsSame(new MemoryStream(data[..^1]), _temp["f"], _ => { }), size + " shorter");
            data[^1]++;
            Assert.False(CopyCheck.IsSame(new MemoryStream(data), _temp["f"], _ => { }), size + " changed");
        }
    }

    [Fact]
    public void Files_go_to_the_phone()
    {
        _temp.File(@"src\a.txt", "aaaaaaaa");
        _temp.File(@"src\sub\b.txt", "b");
        _temp.File(@"src\empty.txt", "");
        _temp.Dir(@"src\none");
        File.SetLastWriteTimeUtc(_temp[@"src\a.txt"], new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        _phone.Add("Music/src/sub/old.txt", "old");
        DeviceWriteOperation operation = Run.Ok(Put(new FakePrompts(), @"Music", files: ["src"]));
        Assert.Equal("Music/src/a.txt=aaaaaaaa Music/src/empty.txt= Music/src/none/ Music/src/sub/b.txt=b Music/src/sub/old.txt=old", _phone.Tree);
        Assert.Equal((3, 3, 9L), (operation.FilesDone, operation.FilesTotal, operation.BytesDone));
        Assert.Equal(new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc).Ticks, ListingService.List(_phone[@"Music\src"]).Items.Single(i => i.Name == "a.txt").ModifiedUtcTicks);
        Assert.Contains(_phone["Music"], operation.TouchedDirectories);

        // A date that .NET cannot express is left out, and the files after it are copied as well.
        FileTimes.Set(_temp.File(@"far\a.txt", "far"), FileTimes.Year19860);
        _temp.File(@"far\b.txt", "b");
        Run.Ok(Put(new FakePrompts(), "", files: ["far"]));
        Assert.Contains("far/a.txt=far far/b.txt=b", _phone.Tree);
        Assert.Equal(0, ListingService.List(_phone["far"]).Items.Single(i => i.Name == "a.txt").ModifiedUtcTicks);

        // Into a new directory, and with links that lead in circles.
        _temp.Junction(@"src\round", _temp["src"]);
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        Run.Ok(Put(prompts, @"New\Deep", move: true, files: ["src"]));
        Assert.Contains("Directory links cannot be copied", Assert.Single(prompts.Errors));
        Assert.Contains("New/Deep/src/sub/b.txt=b", _phone.Tree);
        Assert.Equal(["round"], Directory.EnumerateFileSystemEntries(_temp["src"]).Select(Path.GetFileName));

        DeviceWriteOperation beside = new([new(_temp.File("c.txt"), _phone.Path + @"\c.txt")], false) { Prompts = prompts };
        beside.Run();
        Assert.Contains("beside the storages", prompts.Errors[^1]);
        DeviceWriteOperation large = Put(prompts, "", files: ["large.bin"]);
        using (FileStream file = File.Create(_temp["large.bin"])) file.SetLength(130_000_000);
        large.Run();
        Assert.Contains("Not enough free space on the device", large.Error!.Message);
    }

    [Fact]
    public void A_file_on_the_phone_is_only_replaced_by_a_complete_one()
    {
        _temp.File(@"src\a.txt", "new contents");
        FakePhone.Node Old()
        {
            _phone.Root.Children[0].Children.Clear();
            _phone.Changes.Clear();
            _phone.Before = (_, _) => { };
            return _phone.Add("a.txt", "old");
        }
        var skip = new FakePrompts { ErrorAnswer = ErrorChoice.Skip, ConflictAnswer = ConflictChoice.Overwrite };
        string[] file = [@"src\a.txt"];

        Old();
        Run.Ok(Put(skip, "", files: file));
        Assert.Equal(("a.txt=new contents", 1), (_phone.Tree, skip.Conflicts));
        Assert.Equal(["write", "rename", "rename", "delete"], _phone.Changes.Select(c => c.Split(' ')[0]));
        Assert.EndsWith(".txt", _phone.Changes[0]); // phones look for pictures by that

        Old();
        _phone.Before = (what, _) => { if (what == "piece") throw new IOException("gone"); };
        Run.Ok(Put(skip, "", files: file));
        Assert.Equal("a.txt=old", _phone.Tree);

        // A camera that cannot rename.
        Old();
        _phone.CanRename = false;
        Run.Ok(Put(skip, "", files: file));
        Assert.Equal("a.txt=old", _phone.Tree);
        Assert.Contains("Delete it first", skip.Errors[^1]);
        _phone.CanRename = true;

        // The first renaming works, and the second does not: the old one gets its name back.
        Old();
        int renames = 0;
        _phone.Before = (what, _) => { if (what == "rename" && ++renames == 2) throw new IOException("no"); };
        Run.Ok(Put(skip, "", files: file));
        Assert.Equal(("a.txt=old", 3), (_phone.Tree, renames));

        // From then on nothing works any more: both are still there, and the message says how they are called.
        Old();
        renames = 0;
        _phone.Before = (what, _) => { if (what == "rename" && ++renames >= 2) throw new IOException("no"); };
        Run.Ok(Put(skip, "", move: true, files: file));
        Assert.Contains("=old", _phone.Tree);
        Assert.Contains("=new contents", _phone.Tree);
        Assert.Contains(_phone.Root.Children[0].Children[0].Name, skip.Errors[^1]);
        Assert.True(File.Exists(_temp[file[0]]));

        Old().Modified = DateTime.UtcNow.AddDays(1);
        Run.Ok(Put(skip, "", policy: ConflictChoice.OverwriteOlder, files: file));
        Run.Ok(Put(skip, "", policy: ConflictChoice.RenameAll, files: file));
        Assert.Equal("a (2).txt=new contents a.txt=old", _phone.Tree);
        Run.Ok(Put(skip, "", policy: ConflictChoice.OverwriteOtherSize, files: file));
        Assert.Equal("a (2).txt=new contents a.txt=new contents", _phone.Tree);
        _temp.File(@"src\a.txt", "NEW CONTENTS");
        Run.Ok(Put(skip, "", policy: ConflictChoice.OverwriteOtherSize, files: file));
        Assert.Equal("a (2).txt=new contents a.txt=new contents", _phone.Tree);
        // Two with the same name on the device: nobody can tell which one is meant.
        _phone.Add("a.txt", "other");
        Run.Ok(Put(skip, "", policy: ConflictChoice.OverwriteAll, files: file));
        Assert.Contains("several times", skip.Errors[^1]);
        Assert.Contains("a.txt=new contents a.txt=other", _phone.Tree);
    }

    [Theory]
    [InlineData("piece", true)]
    [InlineData("written", true)]
    [InlineData("read", true)]
    [InlineData("piece", false)]
    [InlineData("written", false)]
    [InlineData("read", false)]
    public void Cancelling_leaves_nothing_unfinished_on_the_phone(string moment, bool overwrite)
    {
        string source = _temp.File("a.txt", "new contents");
        if (overwrite) _phone.Add("a.txt", "old");
        DeviceWriteOperation operation = Put(new FakePrompts(), "", move: true, policy: ConflictChoice.OverwriteAll, verify: true, files: ["a.txt"]);
        _phone.Before = (what, _) => { if (what == moment) operation.Cancel(); };
        operation.Run();
        Assert.Equal(OperationState.Cancelled, operation.State);
        Assert.Equal(overwrite ? "a.txt=old" : "", _phone.Tree);
        Assert.True(File.Exists(source));
        if (moment != "read") return;

        // And the other way: the original stays on the phone.
        _phone.Root.Children[0].Children.Clear();
        _phone.Add("b.txt", "contents");
        int reads = 0;
        DeviceReadOperation back = Get(new FakePrompts(), "x", move: true, verify: true, files: ["b.txt"]);
        _phone.Before = (what, _) => { if (what == "read" && ++reads == 7) back.Cancel(); };
        back.Run();
        Assert.Equal((OperationState.Cancelled, "b.txt=contents", ""), (back.State, _phone.Tree, Directory.Exists(_temp["x"]) ? Local("x") : ""));
    }

    [Fact]
    public void A_cancel_in_the_middle_of_replacing_waits_for_its_end()
    {
        _temp.File("a.txt", "new contents");
        _phone.Add("a.txt", "old");
        DeviceWriteOperation operation = Put(new FakePrompts(), "", policy: ConflictChoice.OverwriteAll, files: ["a.txt"]);
        _phone.Before = (what, _) => { if (what == "rename") { operation.Cancel(); Thread.Sleep(30); } };
        operation.Run();
        Assert.Equal("a.txt=new contents", _phone.Tree);

        // "Cancel" as the answer to a question ends it as well, and is no error.
        operation = Put(new FakePrompts { ConflictAnswer = ConflictChoice.Cancel }, "", files: ["a.txt"]);
        operation.Run();
        Assert.Equal((OperationState.Cancelled, "a.txt=new contents"), (operation.State, _phone.Tree));
    }

    [Fact]
    public void Moving_to_the_phone_deletes_only_what_has_not_changed()
    {
        _temp.File(@"src\a.txt", "aaaaaaaa");
        _temp.File(@"src\b.txt", "b");
        File.SetAttributes(_temp[@"src\b.txt"], FileAttributes.ReadOnly);
        _phone.Before = (what, name) => { if (what == "written" && name == "a.txt") File.WriteAllText(_temp[@"src\a.txt"], "newer"); };
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        Run.Ok(Put(prompts, "", move: true, files: ["src"]));
        Assert.Contains("has written to the file", Assert.Single(prompts.Errors));
        Assert.Equal(("src/a.txt=aaaaaaaa src/b.txt=b", "a.txt=newer"), (_phone.Tree, Local("src")));
    }

    [Fact]
    public void Deleting_takes_only_what_was_seen()
    {
        _phone.Add("d/a.txt", "a");
        _phone.Add("d/sub/b.txt", "b");
        _phone.Add("d/keep/k.txt", "k");
        _phone.Add("other.txt", "o");
        _phone.Before = (what, name) =>
        {
            if (what == "delete" && name == "k.txt") throw new IOException("write protected");
            if (what == "delete" && name == "b.txt") _phone.Add("d/sub/new.txt", "new");
        };
        var prompts = new FakePrompts { ErrorAnswer = ErrorChoice.Skip };
        DeviceDeleteOperation operation = Run.Ok(new DeviceDeleteOperation([_phone["d"]]) { Prompts = prompts });
        Assert.Equal("d/keep/k.txt=k d/sub/new.txt=new other.txt=o", _phone.Tree);
        Assert.Equal((2, 2), (prompts.Errors.Count, operation.Skipped));

        _phone.Before = (_, _) => { };
        Run.Ok(new DeviceDeleteOperation([_phone["d"]]) { Prompts = prompts });
        Assert.Equal("other.txt=o", _phone.Tree);
        operation = new DeviceDeleteOperation([_phone[""]]) { Prompts = prompts };
        operation.Run();
        Assert.Contains("whole storage", operation.Error!.Message);
        Assert.Equal("other.txt=o", _phone.Tree);
    }

    private static (string Found, string Problems) Search(SearchQuery query, CancellationToken ct = default)
    {
        var search = new SearchEngine(query);
        search.RunAsync(ct).GetAwaiter().GetResult();
        return (string.Join(" ", search.Results.Select(i => i.InnerPath![(i.InnerPath!.IndexOf('\\') + 1)..].Replace("Internal storage\\", "").Replace('\\', '/')).Order(StringComparer.Ordinal)), string.Join(" | ", search.Problems));
    }

    [Fact]
    public void A_phone_is_searched_like_a_drive()
    {
        _phone.Add("DCIM/a.jpg", "1");
        _phone.Add("DCIM/2025/b.jpg", "12345");
        _phone.Add("DCIM/2025/deep/c.jpg", "1");
        _phone.Add("DCIM/.thumbnails/d.jpg", "1").Modified = null;
        _phone.Add("Music/one; two/e.mp3", "1");
        SearchQuery all = new() { StartPath = _phone[""], Masks = "*.jpg" };
        int before = _phone.Opened;
        Assert.Equal(("DCIM/.thumbnails/d.jpg DCIM/2025/b.jpg DCIM/2025/deep/c.jpg DCIM/a.jpg", ""), Search(all));
        Assert.InRange(_phone.Opened - before, 1, 2); // one more tells the name of the phone
        Assert.Equal(("DCIM/2025/b.jpg DCIM/a.jpg", ""), Search(all with { StartPath = _phone["DCIM"], Depth = 1, ExcludeDirectories = ".*" }));
        Assert.Equal(("DCIM/a.jpg", ""), Search(all with { StartPath = _phone["DCIM"], Depth = 0 }));
        Assert.Equal(("DCIM/2025/b.jpg", ""), Search(all with { SizeFrom = 3 }));
        Assert.Equal(("DCIM/2025", ""), Search(all with { Masks = "2025" }));
        // The whole device with its storages, and the name of the phone in other letters.
        Assert.Equal(("Music/one; two/e.mp3", ""), Search(all with { StartPath = _phone.Path.ToUpperInvariant().Replace("THIS PC", "This PC"), Masks = "*.mp3" }));

        // Several directories, and one whose name has a semicolon.
        Assert.Equal(("DCIM/2025/b.jpg DCIM/2025/deep/c.jpg Music/one; two/e.mp3", ""), Search(all with { StartPath = $"{_phone[@"DCIM\2025"]};\"{_phone[@"Music\one; two"]}\"", Masks = "*.jpg;*.mp3" }));
        Assert.Equal(("Music/one; two/e.mp3", ""), Search(all with { StartPath = _phone[@"Music\one; two"], Masks = "*" }));

        // What cannot be done is said.
        Assert.Contains("cannot be searched for a text", Search(all with { Text = "x" }).Problems);
        _temp.File("local.jpg");
        Assert.Contains("only be searched alone", Search(all with { StartPath = $"{_phone["DCIM"]};{_temp[""]}" }).Problems);
        using (var other = new FakePhone()) Assert.Contains("only be searched alone", Search(all with { StartPath = $"{_phone["DCIM"]};{other[""]}" }).Problems);
        Assert.Contains("Not found", Search(all with { StartPath = _phone["Gone"] }).Problems);
        _phone.Root.Children.Clear();
        Assert.Contains("shows no files", Search(all with { StartPath = _phone.Path }).Problems);
        Assert.Contains("Not found", Search(all).Problems);
        Assert.Empty(_phone.Changes);
    }

    [Fact]
    public void A_search_does_not_hide_that_the_phone_was_lost()
    {
        for (int i = 0; i < 5; i++) _phone.Add($"{i}/f.txt", "1");
        SearchQuery query = new() { StartPath = _phone[""], Masks = "*.txt" };
        const string all = "0/f.txt 1/f.txt 2/f.txt 3/f.txt 4/f.txt";

        // It breaks once and is back at once.
        int left = 3;
        _phone.OnList = () => { if (--left == 0) { _phone.IsConnected = false; _phone.IsConnected = true; throw new IOException("The device does not answer any more."); } };
        Assert.Equal((all, ""), Search(query));

        // One directory is refused, as those of other apps are.
        left = 6;
        _phone.OnList = () => { if (--left == 0) throw new IOException("Access denied."); };
        var (found, problems) = Search(query);
        Assert.Equal((4, ""), (found.Split(' ').Length, problems));

        // Gone for good.
        left = 6;
        _phone.OnList = () => { if (--left == 0) { _phone.IsConnected = false; throw new IOException("The device does not answer any more."); } };
        (found, problems) = Search(query);
        Assert.InRange(found.Split(' ').Length, 1, 4);
        Assert.Contains("ended early", problems);
        _phone.IsConnected = true;

        using var cancel = new CancellationTokenSource();
        left = 4;
        _phone.OnList = () => { if (--left == 0) cancel.Cancel(); };
        Assert.ThrowsAny<OperationCanceledException>(() => Search(query, cancel.Token));
        Assert.Equal(0, _phone.Open);
    }

    [Fact]
    public void Files_from_different_directories_do_not_replace_each_other()
    {
        void Fill()
        {
            _phone.Add("a/folder.jpg", "first");
            _phone.Add("b/folder.jpg", "second");
            _phone.Add("d/sub/x.txt", "x");
            _phone.Add("e/sub/x.txt", "other x");
        }
        Fill();
        string[] files = [@"a\folder.jpg", @"b\folder.jpg", @"d\sub", @"e\sub"];

        // "Overwrite all" was meant for what was there before.
        var prompts = new FakePrompts { ConflictAnswer = ConflictChoice.Skip };
        DeviceReadOperation operation = Run.Ok(Get(prompts, "skip", move: true, policy: ConflictChoice.OverwriteAll, files: files));
        Assert.Equal((2, "folder.jpg=first sub/x.txt=x"), (prompts.Conflicts, Local("skip")));
        Assert.Equal("a/ b/folder.jpg=second d/ e/sub/x.txt=other x", _phone.Tree);

        prompts = new FakePrompts { ConflictAnswer = ConflictChoice.RenameAll };
        Run.Ok(Get(prompts, "skip", move: true, files: files[1..2].Append(files[3]).ToArray()));
        Assert.Equal("folder (2).jpg=second folder.jpg=first sub/x (2).txt=other x sub/x.txt=x", Local("skip"));
        Assert.Equal("a/ b/ d/ e/", _phone.Tree);

        // A directory together with files in it, in both orders.
        foreach (string[] both in new string[][] { [@"d\sub", @"d\sub\x.txt"], [@"d\sub\x.txt", @"d\sub"] })
        {
            _phone.Root.Children[0].Children.Clear();
            Fill();
            prompts = new FakePrompts();
            Run.Ok(Get(prompts, "both", files: both));
            Assert.Equal("sub/x.txt=x x.txt=x", Local("both"));
            Directory.Delete(_temp["both"], true);
            Run.Ok(Get(prompts, "both", move: true, files: both));
            Assert.Equal("sub/x.txt=x", Local("both"));
            Directory.Delete(_temp["both"], true);
            Assert.DoesNotContain("d/sub", _phone.Tree);
            _phone.Add("d/sub/x.txt", "x");
            Run.Ok(new DeviceDeleteOperation([.. both.Select(f => _phone[f])]) { Prompts = prompts });
            Assert.DoesNotContain("d/sub", _phone.Tree);
            Assert.Contains("e/sub/x.txt=other x", _phone.Tree);
            Assert.Empty(prompts.Errors);
        }
    }
}

[Collection("ui")]
public sealed class DeviceWindowTests(UiThread ui)
{
    private static async Task Answer(string button, string expected)
    {
        MessageDialog dialog = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(dialog), t => t.Text.Contains(expected));
        await Ui.Click(dialog, button);
        await Ui.Until(() => !System.Windows.Application.Current.Windows.OfType<MessageDialog>().Any(), "the closed question");
    }

    [Fact]
    public Task Long_names_are_shortened_after_a_question() => ui.Run(async () =>
    {
        using var phone = new FakePhone();
        string name = string.Concat(Enumerable.Repeat("Природа и звуки леса. ", 7)) + "Птицы.mp3";
        await using TestWindow test = await TestWindow.OpenAsync(temp => temp.File($@"left\{name}", "music"));
        Assert.True(await test.Main.Right_.NavigateAsync(phone[""]));
        test.Main.Left_.SelectName(name);
        foreach (string button in new[] { "Skip", "Shorten" })
        {
            await test.Press("F5");
            await Ui.Click(await Ui.Window<CopyDialog>(), "Copy");
            await Ui.Shot(await Ui.Window<MessageDialog>(), "long-name");
            await Answer(button, "too long for a phone or camera");
            if (button == "Skip") await Ui.Until(() => test.Main.Operations.Active.Count == 0, "the end");
        }
        await Ui.Until(() => test.RightNames.Length == 1, "the copy");
        Assert.Equal(LongNames.Shorten(name), test.RightNames[0]);
        Assert.EndsWith(".mp3", test.RightNames[0]);
    });

    [Fact]
    public Task A_phone_is_opened_and_files_are_copied_in_both_directions() => ui.Run(async () =>
    {
        using var phone = new FakePhone();
        phone.Add("DCIM/a.txt", "from the phone");
        phone.Add("DCIM/b:c.txt", "colon");
        await using TestWindow test = await TestWindow.OpenAsync(temp => temp.File(@"right\up.txt", "from the PC"));
        FilePanel left = test.Main.Left_, right = test.Main.Right_;
        Assert.True(await left.NavigateAsync(Places.ThisPc));
        foreach (string name in new[] { phone.Own!, "Internal storage", "DCIM" })
        {
            Assert.True(left.SelectName(name));
            test.Key(Key.Enter);
            await Ui.Until(() => PathUtil.FileName(left.Tab.Path) == name, name);
        }
        Assert.Equal(["a.txt", "b:c.txt"], test.LeftNames);
        Assert.Equal(("DCIM", $@"This PC\{phone.Own}\Internal storage\DCIM"), (left.Tab.Title, left.Tab.Shown));
        Assert.Equal(left.Tab.Shown, string.Concat(Ui.All<TextBlock>(left.PathSegments).Select(t => t.Text)).TrimStart('\\'));
        Assert.Equal(SizeFormat.Format(123_000_000) + " free", left.SpaceText.Text);
        await Ui.Shot(test.Main, "phone");

        left.Mark(_ => true, true);
        await test.Press("F5");
        CopyDialog copy = await Ui.Window<CopyDialog>();
        await Ui.Click(copy, "Copy");
        await Ui.Until(() => test.RightNames.Length == 3, "the copies");
        Assert.Equal(["a.txt", "b_c.txt", "up.txt"], test.RightNames);
        Assert.Equal("from the phone", File.ReadAllText(test.Temp[@"right\a.txt"]));
        Assert.DoesNotContain(left.Tab.View, i => i.IsSelected);

        // One file with a new name, back to the phone. It gets there without a question, because a directory of that name does not exist.
        test.Main.SetActive(right);
        right.SelectName("up.txt");
        await test.Press("F6");
        copy = await Ui.Window<CopyDialog>();
        TextBox target = Ui.All<TextBox>(copy).First();
        Assert.Equal(phone[@"DCIM\*.*"], target.Text);
        target.Text = phone[@"DCIM\new.txt"];
        await Ui.Click(copy, "Move");
        await Ui.Until(() => test.LeftNames.Contains("new.txt") && !File.Exists(test.Temp[@"right\up.txt"]), "the moved file");
        Assert.Contains("DCIM/new.txt=from the PC", phone.Tree);

        // Neither beside the storages nor from one place on the phone to another.
        Assert.True(await left.NavigateAsync(phone.Path));
        right.SelectName("a.txt");
        await test.Press("F5");
        await Ui.Click(await Ui.Window<CopyDialog>(), "Copy");
        await Answer("OK", "beside the storages");
        Assert.True(await left.NavigateAsync(phone["DCIM"]));
        test.Main.SetActive(left);
        left.SelectName("a.txt");
        Assert.True(await right.NavigateAsync(phone[""]));
        await test.Press("F5");
        await Ui.Click(await Ui.Window<CopyDialog>(), "Copy");
        await Answer("OK", "to another");
        Assert.DoesNotContain(phone.Changes, c => c.Contains("a.txt"));
    });

    [Fact]
    public Task Nobody_is_disturbed_when_the_phone_shows_nothing_any_more() => ui.Run(async () =>
    {
        using var phone = new FakePhone();
        phone.Add("DCIM/README", "1");
        phone.Add("DCIM/readme", "2");
        await using TestWindow test = await TestWindow.OpenAsync();
        FilePanel left = test.Main.Left_;
        Assert.True(await left.NavigateAsync(phone["DCIM"]));
        left.Mark(i => i.Name == "readme", true);
        async Task Refresh(Func<bool> isDone, string what)
        {
            int lists = phone.Lists;
            test.Main.RefreshThisPc();
            await Ui.Until(() => phone.Lists > lists && isDone(), what);
            await Task.Delay(50);
            Assert.Empty(System.Windows.Application.Current.Windows.OfType<MessageDialog>());
        }
        FileItem before = left.Tab.View[^1];
        await Refresh(() => left.Tab.View[^1] != before, "the refresh");
        Assert.Equal(["readme"], left.Tab.View.Where(i => i.IsSelected).Select(i => i.Name));

        phone.OnList = () => throw new IOException("The device is busy.\n\nWait.");
        await Refresh(() => left.Status.Text == "The device is busy.", "the error in the status line");
        Assert.Equal(["README", "readme"], test.LeftNames);
        phone.OnList = () => { };
        phone.Root.Children.Clear(); // "No data transfer"
        await Refresh(() => left.Tab.Path == Places.ThisPc, "This PC");

        Assert.Equal(Places.ThisPc, FilePanel.NearestExisting(phone["DCIM"], default));
        Assert.Null(FilePanel.NearestExisting(@"\\localhost\" + Guid.NewGuid().ToString("N") + @"\photos", default));
    });

    [Fact]
    public Task Files_appear_on_the_phone_while_others_are_still_copied() => ui.Run(async () =>
    {
        using var phone = new FakePhone();
        phone.Add("Music/old.mp3", "0");
        const int files = 40;
        await using TestWindow test = await TestWindow.OpenAsync(temp => { for (int i = 0; i < files; i++) temp.File($@"right\set\{i:00}.mp3", "x"); });
        FilePanel left = test.Main.Left_;
        Assert.True(await left.NavigateAsync(phone["Music"]));
        // The phone nearly always receives a file, and there is only a moment between two of them.
        phone.Before = (what, _) => { if (what == "piece") Thread.Sleep(60); };
        test.Main.SetActive(test.Main.Right_);
        test.Main.Right_.SelectName("set");
        await test.Press("F5");
        await Ui.Click(await Ui.Window<CopyDialog>(), "Copy");
        await Ui.Until(() => test.LeftNames.Contains("set"), "the new directory");
        Assert.NotEmpty(test.Main.Operations.Active);
        Assert.True(await left.NavigateAsync(phone[@"Music\set"]));
        Assert.InRange(test.LeftNames.Length, 0, files - 1);
        await Ui.Until(() => test.LeftNames.Length == files, "the other files"); // also the directory below the target is refreshed at the end
        await Ui.Until(() => test.Main.Operations.Active.Count == 0, "the end of the copy");
        Assert.Empty(System.Windows.Application.Current.Windows.OfType<MessageDialog>());
        Assert.Equal(files, phone.Changes.Count(c => c.StartsWith("write")));
    });

    [Fact]
    public Task A_file_that_exists_is_asked_about_and_not_taken_for_an_archive() => ui.Run(async () =>
    {
        using var phone = new FakePhone();
        phone.Add("a.txt", "from the phone");
        await using TestWindow test = await TestWindow.OpenAsync(temp => { temp.File(@"right\old.txt", "old"); temp.File(@"right\old.zip", "old"); });
        Assert.True(await test.Main.Left_.NavigateAsync(phone[""]));
        async Task Copy(string target)
        {
            test.Main.Left_.SelectName("a.txt");
            await test.Press("F5");
            CopyDialog copy = await Ui.Window<CopyDialog>();
            Ui.All<TextBox>(copy).First().Text = target;
            await Ui.Click(copy, "Copy");
        }
        await Copy(test.Temp[@"right\old.txt"]);
        await Ui.Click(await Ui.Window<ConflictDialog>(), "Overwrite");
        await Ui.Until(() => File.ReadAllText(test.Temp[@"right\old.txt"]) == "from the phone", "the new version");
        await Copy(test.Temp[@"right\old.zip\"]);
        await Answer("OK", "cannot be put into an archive");

        // What stays on the phone is told, also after "Cancel".
        test.Main.SetActive(test.Main.Right_);
        test.Main.Settings.Behavior.VerifyCopies = true;
        phone.Before = (what, _) => { if (what is "read" or "delete") throw new IOException("no"); };
        test.Main.Right_.SelectName("old.zip");
        await test.Press("F5");
        await Ui.Click(await Ui.Window<CopyDialog>(), "Copy");
        MessageDialog error = await Ui.Window<MessageDialog>();
        Assert.Contains(Ui.All<TextBlock>(error), b => b.Text.Contains("is still on the device"));
        await Ui.Click(error, "Cancel");
        await Ui.Until(() => System.Windows.Application.Current.Windows.OfType<MessageDialog>().Any(w => w != error), "the next message");
        await Answer("OK", "can be incomplete or damaged");
        Assert.Equal("a.txt=from the phone old.zip=old", phone.Tree);
    });

    [Fact]
    public Task Commands_know_the_files_of_a_phone_or_say_that_they_do_not() => ui.Run(async () =>
    {
        using var phone = new FakePhone();
        phone.Add("DCIM/a.txt", "from the phone");
        phone.Add("DCIM/sub/b.txt", "12345");
        await using TestWindow test = await TestWindow.OpenAsync();
        FilePanel left = test.Main.Left_;
        Assert.True(await left.NavigateAsync(phone["DCIM"]));

        left.SelectName("a.txt");
        await test.Press("F3");
        ViewerWindow viewer = await Ui.Window<ViewerWindow>();
        viewer.Close();
        string? opened = await test.Main.ExtractToOpenAsync(left.Current!);
        Assert.Equal("from the phone", File.ReadAllText(opened!));
        Assert.True(new FileInfo(opened!).IsReadOnly); // changes would be lost
        File.SetAttributes(opened!, FileAttributes.Normal);

        left.SelectName("sub");
        await left.ToggleWithSizeAsync(false);
        Assert.Equal(5, left.Current!.CalculatedSize);
        left.Mark(_ => true, false, includeDirectories: true);

        foreach (string command in new[] { "cm_Edit", "cm_EditNew", "cm_PackFiles", "cm_MultiRename", "cm_SetFileProperties", "cm_FlatView", "cm_CheckSumCalc", "cm_CopyToClipboard", "cm_ContextMenu", "cm_RenameOnly", "cm_EditComment", "cm_CopySamePanel" })
        {
            await Ui.Post(() => _ = test.Main.RunCommandAsync(command));
            await Answer("OK", "does not work on phones and cameras");
        }
        Assert.Null(left.Context().Directory);
        Assert.Empty(left.Context().Files);

        await test.Press("F7");
        InputDialog input = await Ui.Window<InputDialog>();
        Ui.All<TextBox>(input).First().Text = @"new\deep|second";
        await Ui.Click(input, "OK");
        await Ui.Until(() => test.LeftNames.Contains("second"), "the new directories");
        Assert.Equal("DCIM/a.txt=from the phone DCIM/new/deep/ DCIM/second/ DCIM/sub/b.txt=12345", phone.Tree);
        Assert.Equal("new", left.Current!.Name);

        await test.Press("F7");
        input = await Ui.Window<InputDialog>();
        Ui.All<TextBox>(input).First().Text = new string('ж', 128);
        await Ui.Click(input, "OK");
        await Answer("OK", "it has 256 bytes");

        // Always a question, because nothing brings these back.
        test.Main.Settings.Behavior.ConfirmDelete = false;
        left.SelectName("sub");
        await test.Press("F8");
        await Answer("Cancel", "for good");
        Assert.Contains("sub/b.txt", phone.Tree);
        await test.Press("F8");
        await Answer("Delete", "for good");
        await Ui.Until(() => !test.LeftNames.Contains("sub"), "the deleted directory");
        Assert.DoesNotContain("sub", phone.Tree);

        Assert.True(await left.NavigateAsync(phone.Path));
        left.SelectName("Internal storage");
        await test.Press("F8");
        await Answer("OK", "whole storage");
        Assert.Equal(0, phone.Open);
    });

    [Fact]
    public Task Find_files_searches_the_phone_and_shows_what_it_finds() => ui.Run(async () =>
    {
        using var phone = new FakePhone();
        phone.Add("DCIM/a/folder.jpg", "first");
        phone.Add("DCIM/b/folder.jpg", "second");
        phone.Add("DCIM/b/note.txt", "text");
        phone.Add("Other/folder.jpg", "third");
        await using TestWindow test = await TestWindow.OpenAsync();
        FilePanel left = test.Main.Left_;
        Assert.True(await left.NavigateAsync(phone["DCIM"]));

        async Task<SearchWindow> Search(string start)
        {
            await test.Press("Alt+F7");
            SearchWindow window = await Ui.Window<SearchWindow>();
            Assert.Equal(start, window.Model.Path);
            window.Model.Mask = "folder.jpg";
            await window.Model.SearchAsync();
            return window;
        }
        left.SelectName("b");
        left.Mark(i => i.Name == "b", true, includeDirectories: true);
        SearchWindow search = await Search(phone[@"DCIM\b"]);
        Assert.Equal(phone[@"DCIM\b"], Assert.Single(search.Model.Hits).Directory);
        search.Close();
        left.Mark(_ => true, false, includeDirectories: true);

        search = await Search(phone["DCIM"]);
        Assert.Equal(2, search.Model.Hits.Count);
        search.Model.Selected = search.Model.Hits.Single(h => h.Directory == phone[@"DCIM\b"]);
        search.Model.ViewCommand.Execute();
        ViewerWindow viewer = await Ui.Window<ViewerWindow>();
        viewer.Close();
        await Ui.Post(() => search.Model.EditCommand.Execute());
        await Answer("OK", "cannot be edited");
        await Ui.Click(search, "Show in panel");
        await Ui.Until(() => left.Tab.Listing?.IsFound == true, "the results in the panel");
        Assert.Equal(("Search results", phone["DCIM"]), (left.Tab.Title, left.Tab.Path));
        Assert.Equal([$@"{phone.Own}\Internal storage\DCIM\a\folder.jpg", $@"{phone.Own}\Internal storage\DCIM\b\folder.jpg"], test.LeftNames);
        await Ui.Shot(test.Main, "phone-results");

        // These belong to a directory, and here are several.
        await test.Press("F7");
        await Answer("OK", "cannot be created here");
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_MultiRename"));
        await Answer("OK", "does not work on phones and cameras");

        left.SelectName(test.LeftNames[1]);
        string? opened = await test.Main.ExtractToOpenAsync(left.Current!);
        Assert.Equal(("folder.jpg", "second"), (Path.GetFileName(opened), File.ReadAllText(opened!)));
        File.SetAttributes(opened!, FileAttributes.Normal);

        // Both have one name, so the second one is asked about.
        left.Mark(_ => true, true);
        await test.Press("F5");
        await Ui.Click(await Ui.Window<CopyDialog>(), "Copy");
        await Ui.Click(await Ui.Window<ConflictDialog>(), "Skip");
        await Ui.Until(() => test.Main.Operations.Active.Count == 0, "the end of the copy");
        Assert.Equal("first", File.ReadAllText(test.Temp[@"right\folder.jpg"]));

        // A phone that is locked for a moment takes nothing away, and a deleted file goes from the list.
        var storages = phone.Root.Children;
        phone.Root.Children = [];
        await left.RefreshAsync(isQuiet: true);
        Assert.Equal(2, test.LeftNames.Length);
        Assert.Contains("not there at the moment", left.Status.Text);
        phone.Root.Children = storages;
        left.Mark(_ => true, false);
        left.SelectName(test.LeftNames[0]);
        await test.Press("F8");
        await Answer("Delete", "for good");
        await Ui.Until(() => test.LeftNames.Length == 1, "one result less");
        Assert.Equal("DCIM/a/ DCIM/b/folder.jpg=second DCIM/b/note.txt=text Other/folder.jpg=third", phone.Tree);
        Assert.Equal(left.Tabs.Count - 1, left.Save().Tabs.Count); // results are not kept
        Assert.Empty(System.Windows.Application.Current.Windows.OfType<MessageDialog>());
    });
}
