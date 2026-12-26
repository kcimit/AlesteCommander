using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Controls;
using AlesteCommander.Core.Devices;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Operations;
using AlesteCommander.Dialogs;
using AlesteLink.Core;

namespace AlesteCommander.Tests;

/// <summary>A paired phone whose app runs here, with a temporary directory as its storage. No cable, no real phone and no key of Windows.</summary>
internal sealed class WirelessPhone : ILinkHost, IDisposable
{
    private readonly Func<Task<List<ShellFolder.Item>>> _items = Places.ThisPcItems;
    private readonly Func<ECDsa> _usualKey = LinkPhones.Key;
    private readonly Func<int, CancellationToken, Task<List<string>>> _search = LinkPhones.Search;
    private readonly List<LinkPhone> _phones = LinkPhones.All;
    private readonly X509Certificate2 _certificate = Trust.LoadCertificate(Trust.MakeCertificate());
    private readonly string _directory = Directory.CreateTempSubdirectory("wireless").FullName;
    private readonly List<byte[]> _trusted = [];
    private LinkServer _server;

    public LinkPhone Phone { get; }
    public string? Code;
    public bool IsPairing;

    public WirelessPhone(bool isPaired = true)
    {
        Files = new FileStore(new Dictionary<string, string> { ["Internal storage"] = _directory });
        byte[] secret;
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256)) { secret = key.ExportPkcs8PrivateKey(); if (isPaired) _trusted.Add(key.ExportSubjectPublicKeyInfo()); }
        _server = new LinkServer(_certificate, this, port: 0);
        Phone = new LinkPhone { Id = Id, Name = Name, Address = "127.0.0.1", Port = _server.Port, Certificate = Convert.ToHexString(Trust.HashOf(_certificate)) };
        Places.ThisPcItems = () => Task.FromResult<List<ShellFolder.Item>>([]);
        LinkPhones.Key = () => { var key = ECDsa.Create(); key.ImportPkcs8PrivateKey(secret, out _); return key; };
        LinkPhones.Search = (_, _) => Task.FromResult<List<string>>([]);
        LinkPhones.All = isPaired ? [Phone] : [];
        LinkPhones.SearchAgain();
    }

    public string Name { get; } = "Wireless " + Guid.NewGuid().ToString("N")[..6];
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Version => "1";
    public FileStore Files { get; }
    public string Path => $@"{Places.ThisPc}\{Name} (Wi-Fi)";
    public string this[string relative] => $@"{Path}\Internal storage" + (relative.Length > 0 ? @"\" + relative : "");
    public string Real(string relative) => System.IO.Path.Combine(_directory, relative);

    public void Add(string relative, string text, DateTime? modified = null)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Real(relative))!);
        File.WriteAllText(Real(relative), text);
        if (modified is { } date) File.SetLastWriteTimeUtc(Real(relative), date);
    }

    /// <summary>All files with their contents, unfinished ones as well.</summary>
    public string Tree => string.Join(" ", Directory.GetFiles(_directory, "*", SearchOption.AllDirectories).Select(f => $"{System.IO.Path.GetRelativePath(_directory, f).Replace('\\', '/')}={File.ReadAllText(f)}").Order(StringComparer.Ordinal));

    public void TurnOff() => _server.Dispose();

    public bool IsTrusted(byte[] publicKey) { lock (_trusted) return _trusted.Exists(t => t.AsSpan().SequenceEqual(publicKey)); }
    public bool TakePairing() { bool was = IsPairing; IsPairing = false; return was; }
    public bool Confirm(string pc, string code, byte[] publicKey) { Code = code; lock (_trusted) _trusted.Add(publicKey); return true; }
    public void Changed(string realPath) { }
    public void Log(string text) { }
    public string Report() => "";
    public Action PrepareUpdate(Stream package) => throw new NotSupportedException();
    public IDisposable KeepAwake() => new MemoryStream();

    public void Dispose()
    {
        _server.Dispose();
        (Places.ThisPcItems, LinkPhones.Key, LinkPhones.Search, LinkPhones.All) = (_items, _usualKey, _search, _phones);
        for (int i = 0; ; i++)
            try { Directory.Delete(_directory, true); return; }
            catch (IOException) when (i < 40) { Thread.Sleep(50); }
    }
}

/// <summary>Passes everything on, but breaks the connections a few times after so many bytes.</summary>
internal sealed class Breaker : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly int _port, _most;
    private int _left;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Left => Math.Max(0, Volatile.Read(ref _left));

    public Breaker(int port, int most, int times)
    {
        (_port, _most, _left) = (port, most, times);
        _listener.Start();
        _ = Accept();
    }

    private async Task Accept()
    {
        try { while (true) _ = Pass(await _listener.AcceptTcpClientAsync()); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private async Task Pass(TcpClient near)
    {
        using var _ = near;
        using var far = new TcpClient();
        await far.ConnectAsync(IPAddress.Loopback, _port);
        long passed = 0;
        await Task.WhenAny(Pump(near.GetStream(), far.GetStream()), Pump(far.GetStream(), near.GetStream()));

        async Task Pump(NetworkStream from, NetworkStream to)
        {
            byte[] buffer = new byte[1 << 16];
            try
            {
                for (int count; (count = await from.ReadAsync(buffer)) > 0;)
                {
                    if (Interlocked.Add(ref passed, count) > _most && Interlocked.Decrement(ref _left) >= 0) return;
                    await to.WriteAsync(buffer.AsMemory(0, count));
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }

    public void Dispose() => _listener.Stop();
}

[Collection("ui")] // the list of phones is there for the whole program
public sealed class LinkPhoneTests : IDisposable
{
    private readonly WirelessPhone _phone = new();
    private readonly TempDirectory _temp = new();
    private static readonly DateTime Old = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    public void Dispose()
    {
        _temp.Dispose();
        _phone.Dispose();
    }

    private static string Names(string path) => string.Join(" ", Places.List(path, default)!.Items.Where(i => !i.IsParent).Select(i => i.Name).Order(StringComparer.Ordinal));

    private DeviceWriteOperation Put(FakePrompts prompts, string file, bool move = false, ConflictChoice? policy = null, bool verify = false) =>
        new([new TransferItem(_temp[file], PathUtil.Combine(_phone["Music"], Path.GetFileName(file)))], move) { Prompts = prompts, Policy = policy, Verify = verify, RetryPause = _ => TimeSpan.Zero };

    private DeviceReadOperation Get(FakePrompts prompts, string file, bool move = false) =>
        new([new TransferItem(_phone[file], Path.Combine(_temp["to"], Path.GetFileName(file)))], move) { Prompts = prompts, RetryPause = _ => TimeSpan.Zero };

    [Fact]
    public void A_paired_phone_stands_under_this_pc_and_is_listed()
    {
        _phone.Add(@"DCIM\a.jpg", "picture", Old);
        Assert.Contains($"{_phone.Name} (Wi-Fi)", Names(Places.ThisPc));
        Assert.Equal("Internal storage", Names(_phone.Path));
        Assert.Equal("DCIM", Names(_phone[""]));
        FileItem picture = Places.List(_phone["DCIM"], default)!.Items.Single(i => i.Name == "a.jpg");
        Assert.Equal((7, Old.Ticks), (picture.Length, picture.ModifiedUtcTicks));
        Assert.True(Places.List(_phone["DCIM"], default)!.FreeSpace > 0);
        Assert.True(DeviceFiles.IsDirectory(_phone["DCIM"], default));
        Assert.False(DeviceFiles.IsDirectory(_phone["nothing"], default));
        Assert.Equal((7, 1, 1), DeviceFiles.Measure(_phone[""], default));
    }

    [Fact]
    public void Files_go_there_and_back_with_their_dates()
    {
        _temp.File(@"album\ä 1.mp3", "one");
        _temp.File(@"album\cd 2\2.mp3", "two");
        _temp.File(@"album\empty.txt", "");
        File.SetLastWriteTimeUtc(_temp[@"album\ä 1.mp3"], Old);
        var prompts = new FakePrompts();
        Run.Ok(Put(prompts, "album", verify: true));
        Assert.Equal("Music/album/cd 2/2.mp3=two Music/album/empty.txt= Music/album/ä 1.mp3=one", _phone.Tree);
        Assert.Equal(Old, File.GetLastWriteTimeUtc(_phone.Real(@"Music\album\ä 1.mp3")));
        Directory.CreateDirectory(_temp["to"]);
        Run.Ok(Get(prompts, @"Music\album", move: true));
        Assert.Equal("two", File.ReadAllText(_temp[@"to\album\cd 2\2.mp3"]));
        Assert.Equal(Old, File.GetLastWriteTimeUtc(_temp[@"to\album\ä 1.mp3"]));
        Assert.Equal("", _phone.Tree);
        Assert.Empty(prompts.Errors);
    }

    [Fact]
    public void An_old_file_is_replaced_and_nothing_else_is_left()
    {
        _phone.Add(@"Music\a.mp3", "old", Old);
        _temp.File("a.mp3", "the new one");
        var prompts = new FakePrompts();
        Run.Ok(Put(prompts, "a.mp3", policy: ConflictChoice.OverwriteAll));
        Assert.Empty(prompts.Errors);
        Assert.Equal("Music/a.mp3=the new one", _phone.Tree);
    }

    [Fact]
    public void Ids_stay_with_their_files_when_the_names_change()
    {
        _phone.Add("a", "first");
        _phone.Add(@"d\in", "inside");
        using DeviceFiles device = DeviceFiles.Open(_phone[""], default);
        IDeviceConnection connection = device.Connection;
        DeviceEntry first = device.Find(_phone["a"])!, inside = device.Find(_phone[@"d\in"])!, directory = device.Find(_phone["d"])!;
        connection.Rename(first.Id, "b");
        _phone.Add("a", "second");
        DeviceEntry second = device.Find(_phone["a"])!;
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(("b", 5L), (connection.Get(first.Id)!.Name, connection.Get(first.Id)!.Size));
        connection.Rename(directory.Id, "e");
        Assert.Equal(6, connection.Get(inside.Id)!.Size);
        connection.Delete(second.Id);
        Assert.Null(connection.Get(second.Id));
        Assert.Equal("b=first e/in=inside", _phone.Tree);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void A_broken_connection_is_tried_again_without_a_question(bool toPhone)
    {
        string text = new('x', 3_000_000);
        if (toPhone) _temp.File("big", text); else _phone.Add("big", text);
        Directory.CreateDirectory(_temp["to"]);
        using var breaker = new Breaker(_phone.Phone.Port, 1_000_000, times: 2);
        _phone.Phone.Port = breaker.Port;
        var prompts = new FakePrompts();
        if (toPhone) Run.Ok(Put(prompts, "big")); else Run.Ok(Get(prompts, "big"));
        Assert.Empty(prompts.Errors);
        Assert.Equal(0, breaker.Left);
        Assert.Equal(text, toPhone ? File.ReadAllText(_phone.Real(@"Music\big")) : File.ReadAllText(_temp[@"to\big"]));
        Assert.Single(Directory.GetFiles(_phone.Real(""), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_connection_that_breaks_at_the_start_is_opened_again()
    {
        _temp.File("a.txt", "text");
        using var breaker = new Breaker(_phone.Phone.Port, 0, times: 3);
        _phone.Phone.Port = breaker.Port;
        Run.Ok(Put(new FakePrompts(), "a.txt"));
        Assert.Equal((0, "Music/a.txt=text"), (breaker.Left, _phone.Tree));
    }

    [Fact]
    public void A_cancelled_copy_leaves_nothing_on_the_phone()
    {
        _temp.File("big", new string('x', 30_000_000));
        DeviceWriteOperation copy = Put(new FakePrompts(), "big");
        using var watch = new Timer(_ => { if (copy.CurrentDone > 0) copy.Cancel(); }, null, 0, 1);
        copy.Run();
        Assert.Equal(OperationState.Cancelled, copy.State);
        Assert.Empty(copy.LeftBehind);
        Assert.True(SpinWait.SpinUntil(() => Directory.GetFiles(_phone.Real(""), "*", SearchOption.AllDirectories).Length == 0, 5000));
    }

    [Fact]
    public void A_directory_can_be_opened_while_a_file_is_sent()
    {
        using DeviceFiles device = DeviceFiles.Open(_phone[""], default);
        string id = device.Find(_phone[""])!.Id;
        bool isListed = false;
        int left = 3;
        device.Connection.Write(id, "a", 3, null, buffer =>
        {
            Assert.False(DeviceFiles.IsReceiving);
            isListed = Names(_phone[""]) == "";
            if (left == 0) return 0;
            buffer.AsSpan(0, 3).Fill((byte)'x');
            left = 0;
            return 3;
        });
        Assert.True(isListed);
        Assert.Equal("a=xxx", _phone.Tree);
    }

    [Fact]
    public void A_phone_with_a_new_address_is_found_again()
    {
        string? saved = null;
        void Save() => saved = _phone.Phone.Address;
        LinkPhones.AddressChanged += Save;
        try
        {
            _phone.Phone.Address = "0.0.0.1"; // nobody can be there
            Assert.ThrowsAny<IOException>(() => Places.List(_phone.Path, default));
            Assert.Null(saved);
            LinkPhones.Search = (_, _) => Task.FromResult<List<string>>(["0.0.0.1", "127.0.0.1"]);
            LinkPhones.SearchAgain();
            Assert.Equal("Internal storage", Names(_phone.Path));
            Assert.Equal(("127.0.0.1", "127.0.0.1"), (saved, _phone.Phone.Address));
        }
        finally { LinkPhones.AddressChanged -= Save; }
    }

    [Fact]
    public void A_phone_that_is_turned_off_says_what_to_do()
    {
        _phone.TurnOff();
        Assert.Contains(_phone.Name, Names(Places.ThisPc)); // it stays in the list, without waiting for it
        Assert.Contains("Turn on Aleste Link", Assert.ThrowsAny<IOException>(() => Places.List(_phone.Path, default)).Message);
    }
}

/// <summary>
/// With a real phone, only when ALESTE_LINK_LOCAL names the directory where the tool "alink" keeps its key and the paired phone. Works in a directory of its own below Download, which it removes.
/// </summary>
[Collection("ui")]
public sealed class RealPhoneTests
{
    /// <summary>Only reads.</summary>
    [Fact]
    public void A_real_phone_is_searched()
    {
        if (Environment.GetEnvironmentVariable("ALESTE_LINK_LOCAL") is not { Length: > 0 } local) return;
        var known = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(local, "phone.json"))).RootElement;
        var (key, phones) = (LinkPhones.Key, LinkPhones.All);
        LinkPhones.Key = () => { var own = ECDsa.Create(); own.ImportPkcs8PrivateKey(File.ReadAllBytes(Path.Combine(local, "pc.key")), out _); return own; };
        LinkPhones.All = [new LinkPhone { Id = "real", Name = "Real", Address = known.GetProperty("Address").GetString()!, Port = known.GetProperty("Port").GetInt32(), Certificate = known.GetProperty("Certificate").GetString()! }];
        try
        {
            string music = $@"{Places.ThisPc}\Real (Wi-Fi)\Internal storage\{Environment.GetEnvironmentVariable("ALESTE_LINK_SEARCH") ?? "Music"}";
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var search = new Core.Search.SearchEngine(new Core.Search.SearchQuery { StartPath = music, Masks = "*" });
            search.RunAsync(default).GetAwaiter().GetResult();
            Assert.Empty(search.Problems);
            Console.WriteLine($"searched in {clock.Elapsed.TotalSeconds:0.0} s");
            var all = DeviceFiles.Measure(music, default);
            Console.WriteLine($"counted after {clock.Elapsed.TotalSeconds:0.0} s");
            Assert.Equal((all.Files, all.Directories), (search.Results.Count(i => !i.IsDirectory), search.Results.Count(i => i.IsDirectory)));
            Assert.Equal(all.Files, DeviceFiles.Renew([.. search.Results.Where(i => !i.IsDirectory)], default).Count);
            Console.WriteLine($"{all.Files} files, {all.Directories} directories, looked at again after {clock.Elapsed.TotalSeconds:0.0} s");
        }
        finally { (LinkPhones.Key, LinkPhones.All) = (key, phones); }
    }

    [Fact]
    public void Files_are_copied_replaced_and_moved_on_a_real_phone()
    {
        if (Environment.GetEnvironmentVariable("ALESTE_LINK_LOCAL") is not { Length: > 0 } local) return;
        var known = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(local, "phone.json"))).RootElement;
        var (key, phones) = (LinkPhones.Key, LinkPhones.All);
        LinkPhones.Key = () => { var own = ECDsa.Create(); own.ImportPkcs8PrivateKey(File.ReadAllBytes(Path.Combine(local, "pc.key")), out _); return own; };
        LinkPhones.All = [new LinkPhone { Id = "real", Name = "Real", Address = known.GetProperty("Address").GetString()!, Port = known.GetProperty("Port").GetInt32(), Certificate = known.GetProperty("Certificate").GetString()! }];
        string directory = $"aleste test {Guid.NewGuid():N}", place = $@"{Places.ThisPc}\Real (Wi-Fi)\Internal storage\Download\{directory}";
        using var temp = new TempDirectory();
        try
        {
            var date = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            for (int i = 0; i < 20; i++) File.SetLastWriteTimeUtc(temp.File($@"{directory}\sub\{i} ä.txt", new string('x', i * 1000)), date);
            using (var big = File.Create(temp[$@"{directory}\big.bin"])) new MadeUpFile(60_000_000).CopyTo(big);
            var prompts = new FakePrompts();
            DeviceWriteOperation Put(bool verify, ConflictChoice? policy = null) => new([new TransferItem(temp[directory], place)], move: false) { Prompts = prompts, Verify = verify, Policy = policy };
            Run.Ok(Put(verify: true));
            Assert.Equal((60_190_000, 21, 1), DeviceFiles.Measure(place, default) is var all ? (all.Bytes, all.Files, all.Directories) : default);
            File.WriteAllText(temp[$@"{directory}\sub\1 ä.txt"], "changed");
            Run.Ok(Put(verify: false, ConflictChoice.OverwriteOlder));
            Listing sub = Places.List(place + @"\sub", default)!;
            Assert.Equal((20, 7L), (sub.Items.Count(i => !i.IsParent), sub.Items.Single(i => i.Name == "1 ä.txt").Length));
            Assert.Equal(date.Ticks, sub.Items.Single(i => i.Name == "5 ä.txt").ModifiedUtcTicks);
            Directory.CreateDirectory(temp["back"]);
            Run.Ok(new DeviceReadOperation([new TransferItem(place, temp[$@"back\{directory}"])], move: true) { Prompts = prompts, Verify = true });
            foreach (string file in Directory.GetFiles(temp[directory], "*", SearchOption.AllDirectories))
                Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(temp[$@"back\{directory}\{Path.GetRelativePath(temp[directory], file)}"]));
            Assert.False(DeviceFiles.IsDirectory(place, default)); // moved, so nothing is left
            Assert.Empty(prompts.Errors);
        }
        finally
        {
            if (DeviceFiles.IsDirectory(place, default)) new DeviceDeleteOperation([place]) { Prompts = new FakePrompts { ErrorAnswer = ErrorChoice.SkipAll } }.Run();
            (LinkPhones.Key, LinkPhones.All) = (key, phones);
        }
    }
}

[Collection("ui")]
public sealed class PairPhoneTests(UiThread ui)
{
    [Fact]
    public Task A_phone_is_only_paired_after_the_codes_were_compared() => ui.Run(async () =>
    {
        using var phone = new WirelessPhone(isPaired: false) { IsPairing = true };
        phone.Add("a.txt", "text");
        await using TestWindow test = await TestWindow.OpenAsync();
        // As the README says: by its name from the palette.
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_DoAnyCmCommand"));
        PickerDialog palette = await Ui.Window<PickerDialog>();
        TextBox filter = Ui.All<TextBox>(palette).First();
        filter.Text = "cm_PairPhone";
        await Ui.Post(() => Ui.Key(filter, System.Windows.Input.Key.Enter));
        PairPhoneDialog dialog = await Ui.Window<PairPhoneDialog>();
        Button same = Ui.All<Button>(dialog).Single(b => b.Content is "Same code");
        Assert.False(same.IsEnabled);
        Ui.All<ComboBox>(dialog).Single().Text = $"127.0.0.1:{phone.Phone.Port}";
        await Ui.Click(dialog, "Pair");
        await Ui.Until(() => same.IsEnabled, "the answer of the phone");
        Assert.Contains(Ui.All<TextBlock>(dialog), t => t.Text == phone.Code);
        Assert.Empty(test.Main.Settings.Phones);
        await Ui.Shot(dialog, "pair-phone");
        await Ui.Click(dialog, "Same code");
        await Ui.Click(dialog, "Close");
        await Ui.Until(() => test.Main.Active.Tab.Path == Places.ThisPc, "the list with the phone");
        Assert.Equal(phone.Id, Assert.Single(test.Main.Settings.Phones).Id);
        Assert.True(await test.Main.Active.NavigateAsync(phone[""]));
        Assert.True(test.Main.Active.SelectName("a.txt"));
        await Ui.Shot(test.Main, "wireless-phone");
    });
}
