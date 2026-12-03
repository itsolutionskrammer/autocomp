using Avalonia.Controls;
using Avalonia.Interactivity;
using AutoComp.Client;

namespace AutoComp.Mac;

/// <summary>Adresse → Fingerabdruck bestätigen → anmelden. (Einen Server einrichten geht nur auf Windows.)</summary>
public partial class ConnectWindow : Window
{
    readonly ClientConfig _cfg;
    string? _seenFingerprint;

    /// <summary>true, wenn angemeldet und gespeichert.</summary>
    public bool Done { get; private set; }

    public ConnectWindow() : this(new ClientConfig(), false) { } // für den XAML-Designer

    public ConnectWindow(ClientConfig cfg, bool relogin)
    {
        InitializeComponent();
        _cfg = cfg;
        AddressBox.Text = cfg.Address;
        if (relogin && cfg.Address.Length > 0)
        {
            LoginName.Text = cfg.UserName;
            ShowLogin("Die Anmeldung ist abgelaufen oder wurde zurückgesetzt.");
        }
        Opened += (_, _) => (LoginPanel.IsVisible ? LoginPassword : AddressBox).Focus();
    }

    void Show(Control panel)
    {
        foreach (var p in new Control[] { AddressPanel, FingerprintPanel, LoginPanel }) p.IsVisible = p == panel;
        Say(null);
    }

    void ShowLogin(string? intro = null)
    {
        Show(LoginPanel);
        LoginIntro.Text = intro ?? $"Mit deinem AutoComp-Konto auf {_cfg.Address}.";
        (string.IsNullOrEmpty(LoginName.Text) ? LoginName : LoginPassword).Focus();
    }

    void Say(string? text, bool error = false)
    {
        Status.Text = text ?? "";
        Status.IsVisible = text is not null;
        Status.Classes.Set("Error", error);
        Status.Classes.Set("Secondary", !error);
    }

    void OnBack(object? sender, RoutedEventArgs e)
    {
        Show(AddressPanel);
        AddressBox.Focus();
    }

    async void OnAddress(object? sender, RoutedEventArgs e)
    {
        var address = AddressBox.Text?.Trim() ?? "";
        if (address.Length == 0) return;
        AddressButton.IsEnabled = false;
        Say("Verbinde …");
        try
        {
            _cfg.Address = address;
            var (info, fingerprint) = await ServerConnection.Probe(_cfg);
            if (info.Protocol != Protocol.Version)
            {
                Say($"Der Server hat AutoComp {info.Version} – passt nicht zu dieser App. Bitte beide auf dieselbe Version aktualisieren.", true);
                return;
            }
            _seenFingerprint = fingerprint;
            if (_cfg.IsLocal || fingerprint.Equals(_cfg.Fingerprint, StringComparison.OrdinalIgnoreCase)) OnTrust(sender, e);
            else
            {
                Show(FingerprintPanel);
                FingerprintIntro.Text = _cfg.Fingerprint.Length > 0
                    ? $"⚠ Der Server „{info.Machine}“ meldet einen ANDEREN Fingerabdruck als beim letzten Mal. Normal, wenn er neu eingerichtet wurde – sonst nicht verbinden."
                    : $"Server „{info.Machine}“ (AutoComp {info.Version}) gefunden. Sein Fingerabdruck:";
                FingerprintText.Text = fingerprint;
            }
        }
        catch (Exception ex)
        {
            Say($"Server nicht erreichbar: {ServerConnection.Clean(ex)}\nLäuft er, und ist Port {Protocol.DefaultPort} in seiner Firewall freigegeben?", true);
        }
        finally { AddressButton.IsEnabled = true; }
    }

    void OnTrust(object? sender, RoutedEventArgs e)
    {
        _cfg.Fingerprint = _seenFingerprint!;
        ShowLogin();
    }

    async void OnLogin(object? sender, RoutedEventArgs e)
    {
        LoginButton.IsEnabled = false;
        Say("Melde an …");
        try
        {
            await ServerConnection.Login(_cfg, LoginName.Text ?? "", LoginPassword.Text ?? "");
            _cfg.Save();
            Done = true;
            Close();
        }
        catch (Exception ex) { Say(ServerConnection.Clean(ex), true); }
        finally { LoginButton.IsEnabled = true; }
    }
}
