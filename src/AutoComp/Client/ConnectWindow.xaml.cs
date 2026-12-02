using System.Net.Http;
using System.Windows;
using AutoComp.Server;

namespace AutoComp.Client;

/// <summary>Erster Start bzw. abgelaufene Anmeldung: Server einrichten oder mit einem verbinden, Fingerabdruck bestätigen, anmelden.</summary>
public partial class ConnectWindow
{
    readonly ClientConfig _cfg;
    string? _seenFingerprint;

    public ConnectWindow(ClientConfig cfg, bool relogin)
    {
        InitializeComponent();
        _cfg = cfg;
        if (ServerSetup.IsInstalled()) ConnectHint.Text = "Auf diesem PC ist bereits ein Server eingerichtet – zum Verbinden „localhost“ eingeben.";
        AddressBox.Text = cfg.Address;
        if (relogin)
        {
            LoginName.Text = cfg.UserName;
            ShowLogin("Die Anmeldung ist abgelaufen oder wurde zurückgesetzt.");
        }
    }

    void Show(UIElement panel)
    {
        foreach (var p in new UIElement[] { ModePanel, SetupPanel, AddressPanel, FingerprintPanel, LoginPanel })
            p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = panel == ModePanel || panel == FingerprintPanel ? Visibility.Collapsed : Visibility.Visible;
        Say(null);
    }

    void ShowLogin(string? intro = null)
    {
        Show(LoginPanel);
        LoginIntro.Text = intro ?? $"Mit deinem AutoComp-Konto auf {_cfg.Address}.";
        (LoginName.Text.Length == 0 ? (UIElement)LoginName : LoginPassword).Focus();
    }

    void Say(string? text, bool error = false)
    {
        Status.Text = text ?? "";
        Status.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        Status.Foreground = error ? System.Windows.Media.Brushes.IndianRed : (System.Windows.Media.Brush)FindResource("TextFillColorSecondaryBrush");
    }

    void OnBack(object sender, RoutedEventArgs e) => Show(ModePanel);

    void OnChooseConnect(object sender, RoutedEventArgs e)
    {
        Show(AddressPanel);
        AddressBox.Focus();
    }

    void OnChooseServer(object sender, RoutedEventArgs e)
    {
        Show(SetupPanel);
        // Gibt es schon Benutzer (Server wird neu eingerichtet), meldet man sich danach mit einem davon an.
        Db.Open();
        try { AdminFields.Visibility = Users.Any() ? Visibility.Collapsed : Visibility.Visible; }
        finally { Db.Close(); }
        if (AdminFields.Visibility == Visibility.Visible) AdminName.Focus();
    }

    async void OnSetup(object sender, RoutedEventArgs e)
    {
        var createAdmin = AdminFields.Visibility == Visibility.Visible;
        if (createAdmin && AdminPassword.Password != AdminPassword2.Password) { Say("Die Passwörter stimmen nicht überein.", true); return; }
        SetupButton.IsEnabled = false;
        try
        {
            if (createAdmin)
            {
                Db.Open(); // dieselbe Datenbank wie der Server (gleiches Windows-Konto) – hebt sie ggf. auf das neue Schema
                try { Users.Create(AdminName.Text, AdminPassword.Password, Roles.Admin); }
                finally { Db.Close(); }
                AdminFields.Visibility = Visibility.Collapsed; // bei erneutem Versuch nicht noch einmal anlegen
            }
            Say("Richte den Server ein … (Windows fragt nach Administratorrechten)");
            if (!await ServerSetup.InstallElevated()) { Say("Einrichtung abgebrochen oder fehlgeschlagen.", true); return; }

            _cfg.Address = "localhost";
            Say("Warte auf den Server …");
            for (var i = 0; ; i++)
                try
                {
                    (_, _cfg.Fingerprint) = await ServerConnection.Probe(_cfg); // eigener PC: Fingerabdruck ohne Rückfrage übernehmen
                    break;
                }
                catch (HttpRequestException) when (i < 30) { await Task.Delay(1000); }

            if (createAdmin)
            {
                await ServerConnection.Login(_cfg, AdminName.Text, AdminPassword.Password);
                Done();
            }
            else ShowLogin("Der Server läuft. Melde dich mit einem vorhandenen AutoComp-Konto an.");
        }
        catch (Exception ex) { Say(ServerConnection.Clean(ex), true); }
        finally { SetupButton.IsEnabled = true; }
    }

    async void OnAddress(object sender, RoutedEventArgs e)
    {
        var address = AddressBox.Text.Trim();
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

    void OnTrust(object sender, RoutedEventArgs e)
    {
        _cfg.Fingerprint = _seenFingerprint!;
        ShowLogin();
    }

    async void OnLogin(object sender, RoutedEventArgs e)
    {
        LoginButton.IsEnabled = false;
        Say("Melde an …");
        try
        {
            await ServerConnection.Login(_cfg, LoginName.Text, LoginPassword.Password);
            Done();
        }
        catch (Exception ex) { Say(ServerConnection.Clean(ex), true); }
        finally { LoginButton.IsEnabled = true; }
    }

    void Done()
    {
        _cfg.Save();
        DialogResult = true;
    }
}
