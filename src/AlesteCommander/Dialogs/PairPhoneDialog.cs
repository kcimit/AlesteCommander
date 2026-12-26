using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using AlesteCommander.Core.Devices;
using AlesteLink.Core;

namespace AlesteCommander.Dialogs;

/// <summary>Pairs this PC with a phone that has the app Aleste Link, and forgets such phones again.</summary>
public sealed class PairPhoneDialog : DialogBase
{
    private readonly ComboBox _address = Ui.Combo([], -1, editable: true);
    private readonly TextBlock _state = Ui.Text(""), _code = Ui.Text("", 34);
    private readonly StackPanel _paired = new();
    private readonly Button _pair, _same;
    private readonly CancellationTokenSource _closed = new();
    private LinkPhone? _agreed;
    private bool _isPairing;

    private PairPhoneDialog(Window owner, IEnumerable<LinkPhone> phones) : base(owner, "Phones in the Wi-Fi (Aleste Link)", 560)
    {
        Phones = [.. phones];
        _pair = Ui.Button("Pair", () => _ = PairAsync(), isDefault: true);
        _same = Ui.Button("Same code", Accept);
        (_same.IsEnabled, _code.HorizontalAlignment) = (false, HorizontalAlignment.Center);
        SetBody(Ui.Stack(Ui.Text("Turn on Aleste Link on the phone and tap \"Pair a PC\" there. Keep that screen open.").Margin(0, 0, 0, 6),
            Ui.Form(("Address of the phone", _address)), _code.Margin(0, 8, 0, 4), _state, _paired.Margin(0, 12, 0, 0), Ui.ButtonBar(_pair, _same, Ui.Button("Close", Close))));
        ShowPaired();
        Loaded += (_, _) => { _address.Focus(); _ = SearchAsync(); };
        Closed += (_, _) => _closed.Cancel();
    }

    /// <summary>A new list each time, because other threads read the one that is in use.</summary>
    private List<LinkPhone> Phones { get; set; }

    public static List<LinkPhone> Show(Window owner, IEnumerable<LinkPhone> phones)
    {
        var dialog = new PairPhoneDialog(owner, phones);
        dialog.ShowDialog();
        return dialog.Phones;
    }

    private async Task SearchAsync()
    {
        _state.Text = "Looking for phones in the network …";
        List<string> found;
        try { found = await LinkPhones.FindAsync(_closed.Token); }
        catch (Exception e) when (e is OperationCanceledException or SocketException or System.Net.NetworkInformation.NetworkInformationException) { return; }
        if (_isPairing || _agreed is not null) return;
        string typed = _address.Text;
        _address.ItemsSource = found;
        _address.Text = typed.Length > 0 ? typed : found.FirstOrDefault() ?? "";
        _state.Text = found.Count > 0 ? "Something that could be a phone was found." : "No phone was found. Enter the address that the app shows.";
    }

    private async Task PairAsync()
    {
        string[] parts = _address.Text.Trim().Split(':');
        int port = LinkServer.DefaultPort;
        if (parts[0].Length == 0 || parts.Length > 2 || (parts.Length == 2 && !int.TryParse(parts[1], out port))) { _state.Text = "Enter the address that the app shows, such as 192.168.0.50."; return; }
        (_isPairing, _agreed, _pair.IsEnabled, _same.IsEnabled, _code.Text, _state.Text) = (true, null, false, false, "", "Connecting …");
        try
        {
            LinkPhone phone = await Task.Run(() =>
            {
                using ECDsa key = LinkPhones.Key();
                using LinkClient client = LinkClient.Pair(parts[0], port, key, Environment.MachineName, code => Dispatcher.BeginInvoke(() =>
                    (_code.Text, _state.Text) = (code, "Compare this code with the one on the phone, and answer there first.")), _closed.Token);
                return new LinkPhone { Id = client.Id, Name = client.Name, Address = parts[0], Port = port, Certificate = Convert.ToHexString(client.CertificateHash) };
            });
            _agreed = phone;
            _same.IsEnabled = true;
            _state.Text = $"{phone.Name} has agreed. Did it show the same code? If not, somebody is in between: close this window, and choose \"Forget all PCs\" on the phone.";
        }
        catch (Exception e) when (e is IOException or SocketException or AuthenticationException or CryptographicException or OperationCanceledException) { (_code.Text, _state.Text) = ("", e.Message); }
        (_isPairing, _pair.IsEnabled) = (false, true);
    }

    private void Accept()
    {
        if (_agreed is not { } phone) return;
        Phones = [.. Phones.Where(p => p.Id != phone.Id), phone];
        (_agreed, _same.IsEnabled, _code.Text, _state.Text) = (null, false, "", $"{phone.Name} is paired. It is under \"This PC\" now, as {phone.Name} (Wi-Fi).");
        ShowPaired();
    }

    private void ShowPaired()
    {
        _paired.Children.Clear();
        if (Phones.Count > 0) _paired.Children.Add(Ui.Text("Paired:", dim: true));
        foreach (LinkPhone phone in Phones)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            Button forget = Ui.Button("Forget", () => { Phones = [.. Phones.Where(p => p != phone)]; ShowPaired(); });
            DockPanel.SetDock(forget, Dock.Right);
            row.Children.Add(forget);
            row.Children.Add(Ui.Text($"{phone.Name}, {phone.Address}", wrap: false));
            _paired.Children.Add(row);
        }
    }
}
