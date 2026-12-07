using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using AutoComp.Client;
using AutoComp.Server;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Win32;
using Velopack;
using Velopack.Sources;

namespace AutoComp;

/// <summary>Client-Oberfläche: alles läuft auf dem Server, hier nur Anzeige und Befehle über <see cref="ServerConnection"/>.</summary>
public partial class MainWindow
{
    readonly ServerConnection _con;
    readonly UpdateManager _updates = new(new GithubSource(Protocol.RepoUrl, null, false));
    UpdateInfo? _pendingUpdate;
    readonly ICollectionView _logView;
    readonly DispatcherTimer _logSearchDelay = new() { Interval = TimeSpan.FromMilliseconds(300) };
    bool _saveDone;

    Settings S => _con.Settings;

    public MainWindow(ServerConnection con)
    {
        _con = con;
        _logView = CollectionViewSource.GetDefaultView(con.LogEntries);
        InitializeComponent();

        JobList.ItemsSource = con.Jobs;
        con.Jobs.CollectionChanged += (_, _) => EmptyHint.Visibility = con.Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EngineBox.ItemsSource = Enum.GetValues<Engine>();
        GpuBox.ItemsSource = Enum.GetValues<GpuCodec>();
        ThemeBox.ItemsSource = Enum.GetValues<AppTheme>();
        ThemeBox.SelectedItem = con.Config.Theme;
        UserRoleBox.ItemsSource = new[] { Roles.User, Roles.Admin };
        FingerprintBox.Text = con.Config.Fingerprint;
        InitLogPage();
        _metricsTimer.Tick += async (_, _) => await RefreshMetrics();

        con.SettingsReplaced += BindSettings;
        con.Loaded += OnServerLoaded;
        con.ConnectionChanged += UpdateConnectionUi;
        con.PausedChanged += UpdatePauseButton;
        con.StatsChanged += () => { if (StatsPage.Visibility == Visibility.Visible) _ = RefreshStats(); };
        con.ToolsProgress += s => DownloadStatus.Text = s;
        con.ServerUpdating += v =>
        {
            _serverUpdating = true;
            UpdateText.Text = $"Der Server wird auf Version {v} aktualisiert und startet neu …";
            UpdateBar.Visibility = Visibility.Visible;
        };
        UpdateConnectionUi();
        Loaded += async (_, _) => await ConnectLoop();
    }

    // ---------- Verbindung ----------

    async Task ConnectLoop()
    {
        while (true)
            try
            {
                await _con.Connect();
                return;
            }
            catch (UnauthorizedAccessException) { OnRelogin(this, new RoutedEventArgs()); return; }
            catch (Exception ex)
            {
                ConnectionBarText.Text = $"Server {_con.Config.Address} nicht erreichbar ({ServerConnection.Clean(ex)}) – neuer Versuch in 5 s …";
                await Task.Delay(5000);
            }
    }

    void UpdateConnectionUi()
    {
        var connected = _con.IsConnected;
        foreach (var page in Pages) page.IsEnabled = connected;
        ConnectionBar.Visibility = ReloginButton.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        if (!connected) ConnectionBarText.Text = $"Keine Verbindung zum Server {_con.Config.Address} – verbinde …";
        else if (_serverUpdating) // wieder verbunden = der Server läuft mit der neuen Version
        {
            _serverUpdating = false;
            UpdateBar.Visibility = Visibility.Collapsed;
        }
    }

    bool _serverUpdating;

    void OnServerLoaded()
    {
        var info = _con.Info!;
        var me = _con.Me!;
        UsersNav.Visibility = _con.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        if (!_con.IsAdmin && UsersPage.Visibility == Visibility.Visible) Nav.SelectedIndex = 0;
        foreach (var c in new UIElement[] { HandBrakeBox, FfmpegBox, PickHandBrakeButton, PickFfmpegButton, DownloadButton }) c.IsEnabled = _con.IsAdmin;
        ToolsHint.Visibility = _con.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        _ = LoadGpuInfo();
        ServiceCard.Visibility = _con.Config.IsLocal && _con.IsAdmin && ServerSetup.NeedsMigration() ? Visibility.Visible : Visibility.Collapsed;
        FooterText.Text = $"{info.Machine}\n{me.Name} · {me.Role}";
        ConnectionText.Text = $"Server „{info.Machine}“ ({_con.Config.BaseUri.Authority}) · angemeldet als {me.Name} ({me.Role})";
        VersionText.Text = $"Diese App: {_updates.CurrentVersion?.ToString() ?? "Entwicklung"} · Server: {info.Version}"
                           + (_con.Config.IsLocal ? "\nDie App auf diesem PC wird zusammen mit dem Server aktualisiert." : "");
        if (info.Protocol != Protocol.Version)
        {
            UpdateText.Text = $"Der Server hat AutoComp {info.Version} – diese App passt nicht dazu. Bitte aktualisieren.";
            UpdateBar.Visibility = Visibility.Visible;
        }
        UpdateLogCount();
        if (StatsPage.Visibility == Visibility.Visible) _ = RefreshStats();
        if (UsersPage.Visibility == Visibility.Visible) _ = RefreshUsers();
        _ = CheckUpdates(silent: true);
    }

    void BindSettings()
    {
        var selected = (ProfileList.SelectedItem as Profile)?.Id;
        ProfileList.ItemsSource = S.Profiles;
        ProfileList.SelectedItem = S.Profiles.FirstOrDefault(p => p.Id == selected) ?? S.Profiles.FirstOrDefault();
        FolderList.ItemsSource = S.Folders;
        FoldersPage.DataContext = S;
        ToolsCard.DataContext = S;
    }

    void OnRelogin(object sender, RoutedEventArgs e)
    {
        if (new ConnectWindow(_con.Config, relogin: true) { Owner = IsVisible ? this : null }.ShowDialog() == true) Restart();
    }

    async void OnLogout(object sender, RoutedEventArgs e)
    {
        await Call(nameof(AutoCompHub.Logout));
        _con.Config.Token = null;
        _con.Config.Save();
        Restart();
    }

    /// <summary>Neu starten (andere Adresse/Anmeldung) – „--restart“ wartet, bis diese Instanz beendet ist.</summary>
    void Restart()
    {
        _saveDone = true;
        Process.Start(Environment.ProcessPath!, "--restart");
        Application.Current.Shutdown();
    }

    /// <summary>Hub-Aufruf mit Fehlermeldung statt Ausnahme; false bei Fehler.</summary>
    async Task<bool> Call(string method, params object?[] args)
    {
        try
        {
            await _con.Hub.InvokeCoreAsync(method, args);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ServerConnection.Clean(ex), "AutoComp", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    async Task<T?> Call<T>(string method, params object?[] args)
    {
        try { return await _con.Hub.InvokeCoreAsync<T>(method, args); }
        catch (Exception ex)
        {
            MessageBox.Show(ServerConnection.Clean(ex), "AutoComp", MessageBoxButton.OK, MessageBoxImage.Warning);
            return default;
        }
    }

    async Task Save()
    {
        if (await _con.SaveSettings() is { } error) MessageBox.Show(error, "Einstellungen", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---------- Fenster ----------

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_saveDone) return;
        e.Cancel = true; // erst ungespeicherte Änderungen zum Server schicken
        await Save();
        _saveDone = true;
        Close();
    }

    internal void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>In der Reihenfolge der Navigationseinträge.</summary>
    UIElement[] Pages => [QueuePage, ProfilesPage, FoldersPage, StatsPage, LoadPage, LogPage, UsersPage, SettingsPage];

    async void OnNavigate(object sender, SelectionChangedEventArgs e)
    {
        if (QueuePage is null) return; // während InitializeComponent
        var pages = Pages;
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        _metricsTimer.IsEnabled = LoadPage.Visibility == Visibility.Visible;
        await Save();
        if (LogPage.Visibility == Visibility.Visible) UpdateLogCount();
        if (StatsPage.Visibility == Visibility.Visible) await RefreshStats();
        if (LoadPage.Visibility == Visibility.Visible) await RefreshMetrics();
        if (UsersPage.Visibility == Visibility.Visible) await RefreshUsers();
    }

    // ---------- Auslastung ----------

    readonly DispatcherTimer _metricsTimer = new() { Interval = TimeSpan.FromSeconds(MetricsDto.IntervalSeconds) };
    MetricsDto? _metrics;

    /// <summary>Nur solange die Seite offen ist (Timer läuft nur dann).</summary>
    async Task RefreshMetrics()
    {
        try { _metrics = await _con.Hub.InvokeAsync<MetricsDto>("GetMetrics"); }
        catch (Exception)
        {
            _metrics = null;
            MetricsInfo.Text = _con.IsConnected ? "Die Auslastung zeigt erst ein aktualisierter Server (ab 2.5)." : "Keine Verbindung zum Server.";
            MetricsCharts.Visibility = Visibility.Collapsed;
            return;
        }
        DrawMetrics();
    }

    void OnChartSize(object sender, SizeChangedEventArgs e) => DrawMetrics();

    void DrawMetrics()
    {
        if (_metrics is not { } m) return;
        var s = m.Samples;
        var last = s.LastOrDefault();
        MetricsInfo.Text = m.Note ?? $"Server {_con.Info?.Machine} · letzte Stunde, alle {MetricsDto.IntervalSeconds} s · {m.Cores} Kerne"
                                     + (s.Count < 2 ? " · sammelt gerade erste Werte …" : "");
        MetricsCharts.Visibility = m.Note is null ? Visibility.Visible : Visibility.Collapsed;
        CpuNow.Text = last is null ? "–" : $"{last.Cpu:0} %";
        MemNow.Text = last is null ? "–" : $"{last.Memory:0} %";
        MemSub.Text = last is null ? "" : $"{Chart.Gb(m.MemoryTotal * last.Memory / 100)} von {Chart.Gb(m.MemoryTotal)} belegt";
        var netMax = Chart.NetMax(s.Select(x => Math.Max(x.NetIn, x.NetOut)));
        NetNow.Text = last is null ? "–" : $"↓ {Chart.Rate(last.NetIn)}   ↑ {Chart.Rate(last.NetOut)}";
        NetSub.Text = $"0 – {Chart.Rate(netMax)} · blau empfangen, orange gesendet";
        TempCard.Visibility = s.Any(x => x.Temp is not null) ? Visibility.Visible : Visibility.Hidden;
        TempNow.Text = last?.Temp is { } t ? $"{t:0} °C" : "–";
        Draw(CpuLine, s.Select(x => x.Cpu), 100);
        Draw(MemLine, s.Select(x => x.Memory), 100);
        Draw(NetInLine, s.Select(x => x.NetIn), netMax);
        Draw(NetOutLine, s.Select(x => x.NetOut), netMax);
        Draw(TempLine, s.Select(x => x.Temp ?? 0), 100);
        DiskList.ItemsSource = m.Disks;
        DiskEmpty.Visibility = m.Disks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static void Draw(System.Windows.Shapes.Polyline line, IEnumerable<double> values, double max)
    {
        var area = (FrameworkElement)line.Parent;
        line.Points = new System.Windows.Media.PointCollection(Chart.Points(values.ToList(), max, area.ActualWidth, area.ActualHeight).Select(p => new Point(p.X, p.Y)));
    }

    // ---------- Warteschlange ----------

    void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || !_con.IsConnected) return;
        // Der Server sieht nur seine eigenen Pfade: lokale Laufwerke dieses PCs gehen nicht, Netzlaufwerke als UNC-Pfad schon.
        var usable = _con.Config.IsLocal ? paths.ToList() : paths.Select(ToUnc).OfType<string>().ToList();
        if (usable.Count < paths.Length)
            MessageBox.Show("Nur Dateien auf Netzwerkfreigaben (\\\\server\\freigabe) lassen sich hierher ziehen – der Server sieht die Laufwerke dieses PCs nicht.\n" +
                            "Für Dateien auf dem Server: „Dateien hinzufügen“.", "AutoComp", MessageBoxButton.OK, MessageBoxImage.Information);
        if (usable.Count > 0) _ = Call(nameof(AutoCompHub.Add), [usable.ToArray()]);
    }

    /// <summary>UNC-Pfad oder null. Verbundene Netzlaufwerke (Z:\…) werden in \\server\freigabe\… übersetzt.</summary>
    static string? ToUnc(string path)
    {
        if (path.StartsWith(@"\\")) return path;
        var drive = Path.GetPathRoot(path)?.TrimEnd('\\');
        if (drive is not { Length: 2 }) return null;
        var sb = new StringBuilder(512);
        var len = sb.Capacity;
        return WNetGetConnection(drive, sb, ref len) == 0 ? sb + path[2..] : null;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

    async void OnAddFiles(object sender, RoutedEventArgs e)
    {
        if (RemoteBrowser.Show(this, _con, RemoteBrowser.Mode.Files, "Videodateien oder Ordner auf dem Server") is { } paths)
            await Call(nameof(AutoCompHub.Add), [paths.ToArray()]);
    }

    async void OnScan(object sender, RoutedEventArgs e) => await Call(nameof(AutoCompHub.Scan));
    async void OnPause(object sender, RoutedEventArgs e) => await Call(nameof(AutoCompHub.SetPaused), !_con.Paused);

    void UpdatePauseButton()
    {
        PauseButton.Content = _con.Paused ? "Fortsetzen" : "Pausieren";
        PauseButton.Icon = new Wpf.Ui.Controls.SymbolIcon(_con.Paused ? Wpf.Ui.Controls.SymbolRegular.Play24 : Wpf.Ui.Controls.SymbolRegular.Pause24);
    }

    async void OnClearFinished(object sender, RoutedEventArgs e) => await Call(nameof(AutoCompHub.ClearFinished));
    async void OnCancelJob(object sender, RoutedEventArgs e) => await Call(nameof(AutoCompHub.Cancel), ((Job)((FrameworkElement)sender).DataContext).Id);

    // ---------- Profile ----------

    void OnProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        ProfileEditor.DataContext = ProfileList.SelectedItem;
        ProfileEditor.IsEnabled = ProfileList.SelectedItem is not null;
        _ = RefreshPresetUi();
        UpdatePreview();
    }

    void OnEngineChanged(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    async Task RefreshPresetUi()
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        var has = p.PresetFile.Length > 0;
        PresetChoice.Visibility = RemovePresetButton.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (!has) return;
        List<string> names;
        try { names = await _con.Hub.InvokeAsync<List<string>>(nameof(AutoCompHub.PresetNames), p.Id); }
        catch (Exception) { names = []; } // z.B. Profil noch nicht gespeichert
        if (ProfileList.SelectedItem != p) return; // inzwischen anderes Profil gewählt
        PresetFileText.Text = names.Count > 0
            ? $"Datei: {ServerPath.FileName(p.PresetFile)} · {names.Count} Preset(s) – verwendet wird:"
            : $"⚠ Preset-Datei fehlt auf dem Server oder ist ungültig: {p.PresetFile} – bitte neu importieren.";
        PresetBox.ItemsSource = names;
        PresetBox.SelectedItem = p.PresetName;
        PresetBox.Visibility = names.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async void OnImportPreset(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        var gui = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HandBrake");
        var dlg = new OpenFileDialog // Datei von diesem PC – der Server legt eine eigene Kopie an
        {
            Title = "HandBrake-Preset (JSON) auswählen",
            Filter = "HandBrake-Presets (*.json)|*.json|Alle Dateien|*.*",
            InitialDirectory = Directory.Exists(gui) ? gui : "", // dort liegen auch die Presets der HandBrake-GUI (presets.json)
        };
        if (dlg.ShowDialog() != true) return;
        string content;
        try { content = await File.ReadAllTextAsync(dlg.FileName); }
        catch (IOException ex) { MessageBox.Show(ex.Message, "HandBrake-Preset"); return; }
        await Save(); // der Server kennt das Profil erst nach dem Speichern
        await Call(nameof(AutoCompHub.ImportPreset), p.Id, Path.GetFileName(dlg.FileName), content);
    }

    async void OnRemovePreset(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        p.PresetFile = p.PresetName = "";
        await Save();
        await RefreshPresetUi();
        UpdatePreview();
    }

    async void OnAddProfile(object sender, RoutedEventArgs e)
    {
        var p = new Profile { Engine = Engine.Ffmpeg, Args = "-c:v libx265 -crf 26 -c:a copy" };
        S.Profiles.Add(p);
        ProfileList.SelectedItem = p;
        await Save();
    }

    async void OnDeleteProfile(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is Profile p) S.Profiles.Remove(p);
        await Save();
    }

    void OnPatternChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

    async Task LoadGpuInfo()
    {
        GpuHint.Text = "Grafikkarte des Servers wird geprüft …";
        try { GpuHint.Text = "Auf dem Server: " + await _con.Hub.InvokeAsync<string>("GpuInfo"); }
        catch (Exception) { GpuHint.Text = ""; } // älterer Server
    }

    void UpdatePreview()
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        PatternPreview.Text = $"Beispiel: Urlaub.{p.Extensions.Split(',')[0].Trim()} → {Encoder.OutputName(p.RenamePattern, "Urlaub.mkv", p.Name, DateTime.Now)}.{p.OutputExtension.TrimStart('.')}"
                              + "   ·   Platzhalter: {name} {ext} {date} {profile}"
                              + "\nExistiert die Zieldatei schon (z.B. gleicher Name im selben Ordner), wird sie überschrieben – auch das Original.";
        ArgsHint.Text = p.Engine == Engine.HandBrake
            ? Encoder.UsesPresetFile(p)
                ? $"Zusätzliche HandBrakeCLI-Optionen zum Preset „{p.PresetName}“ (optional), z.B. -q 22. Ein-/Ausgabe setzt AutoComp."
                : "HandBrakeCLI-Optionen, z.B. --preset \"Fast 1080p30\" oder -e x265 -q 24 --all-audio. Ein-/Ausgabe setzt AutoComp."
            : "ffmpeg-Optionen zwischen Ein- und Ausgabe, z.B. -c:v libx265 -crf 26 -c:a copy. Ein-/Ausgabe setzt AutoComp.";
    }

    // ---------- Ordner ----------

    async void OnAddFolder(object sender, RoutedEventArgs e)
    {
        if (RemoteBrowser.Show(this, _con, RemoteBrowser.Mode.Folder, "Zu überwachenden Ordner auf dem Server wählen") is not [var folder]) return;
        if (S.Folders.All(f => !f.Path.Equals(folder, StringComparison.OrdinalIgnoreCase)))
            S.Folders.Add(new WatchFolder { Path = folder });
        await Save();
    }

    async void OnRemoveFolder(object sender, RoutedEventArgs e)
    {
        S.Folders.Remove((WatchFolder)((FrameworkElement)sender).DataContext);
        await Save();
    }

    void OnPickOutput(object sender, RoutedEventArgs e)
    {
        if (RemoteBrowser.Show(this, _con, RemoteBrowser.Mode.Folder, "Ausgabeordner auf dem Server wählen", S.OutputFolder) is [var folder])
            OutputBox.Text = S.OutputFolder = folder;
    }

    // ---------- Einstellungen ----------

    void OnPickHandBrake(object sender, RoutedEventArgs e) => PickExe("HandBrakeCLI", S.HandBrakePath, p => S.HandBrakePath = p);
    void OnPickFfmpeg(object sender, RoutedEventArgs e) => PickExe("ffmpeg", S.FfmpegPath, p => S.FfmpegPath = p);

    void PickExe(string name, string current, Action<string> set)
    {
        if (RemoteBrowser.Show(this, _con, RemoteBrowser.Mode.File, $"{name} auf dem Server auswählen", current.Length > 0 ? ServerPath.Parent(current) : null, name) is not [var file]) return;
        set(file);
        ToolsCard.DataContext = null; // Settings meldet keine Änderungen – neu binden
        ToolsCard.DataContext = S;
    }

    async void OnDownloadTools(object sender, RoutedEventArgs e)
    {
        DownloadButton.IsEnabled = false;
        await Save();
        await Call(nameof(AutoCompHub.DownloadTools)); // Fortschritt kommt über ToolsProgress, neue Pfade über SettingsChanged
        DownloadButton.IsEnabled = true;
    }

    void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeBox.SelectedItem is not AppTheme theme || _con is null || theme == _con.Config.Theme) return;
        _con.Config.Theme = theme;
        _con.Config.Save();
        App.ApplyTheme(theme);
    }

    // ---------- Updates ----------

    async void OnMigrateService(object sender, RoutedEventArgs e)
    {
        ServiceButton.IsEnabled = false;
        ServiceStatus.Text = "Richte den Dienst ein …";
        var ok = await ServerSetup.InstallElevated();
        ServiceStatus.Text = ok ? "Fertig – der Server läuft jetzt als Windows-Dienst." : "Abgebrochen oder fehlgeschlagen – der Server läuft weiter wie bisher.";
        ServiceButton.IsEnabled = !ok;
    }

    void OnCheckUpdates(object sender, RoutedEventArgs e) => _ = CheckUpdates(silent: false);

    /// <summary>
    /// Die App aktualisiert sich selbst – außer auf dem Server-PC: dort teilt sie sich den Programmordner mit dem Server,
    /// dessen Update ersetzt sie mit. Ein Update aus der App heraus würde dort den Server beenden (Velopack beendet alle
    /// Prozesse aus dem Programmordner) und nicht als Server neu starten.
    /// </summary>
    async Task CheckUpdates(bool silent)
    {
        var status = new List<string>();
        if (_con.IsAdmin)
        {
            var v = silent ? await TryCheckServer() : await Call<string?>(nameof(AutoCompHub.CheckServerUpdate));
            ServerUpdateButton.Visibility = v is null ? Visibility.Collapsed : Visibility.Visible;
            if (v is not null) ServerUpdateButton.Content = $"Server auf {v} aktualisieren";
            status.Add(v is null ? "Server ist aktuell." : $"Server: Version {v} verfügbar.");
        }
        if (!_con.Config.IsLocal)
        {
            if (!_updates.IsInstalled) status.Add("Updates der App nur in der installierten Version.");
            else
                try
                {
                    _pendingUpdate = await _updates.CheckForUpdatesAsync();
                    status.Add(_pendingUpdate is null ? "Die App ist aktuell." : $"App: Version {_pendingUpdate.TargetFullRelease.Version} verfügbar.");
                    if (_pendingUpdate is not null)
                    {
                        UpdateText.Text = $"Update der App verfügbar: Version {_pendingUpdate.TargetFullRelease.Version}";
                        UpdateBar.Visibility = Visibility.Visible;
                    }
                }
                catch (Exception ex) { status.Add("Update-Prüfung fehlgeschlagen: " + ex.Message); }
        }
        if (!silent || _pendingUpdate is not null) UpdateStatus.Text = string.Join(" ", status);

        async Task<string?> TryCheckServer()
        {
            try { return await _con.Hub.InvokeAsync<string?>(nameof(AutoCompHub.CheckServerUpdate)); }
            catch (Exception) { return null; }
        }
    }

    async void OnApplyUpdate(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null) return;
        if (_con.Config.IsLocal) return; // siehe CheckUpdates
        try
        {
            ApplyUpdateButton.IsEnabled = false;
            UpdateText.Text = "Lade Update …";
            await Save();
            await _updates.DownloadUpdatesAsync(_pendingUpdate, p => Dispatcher.Invoke(() => UpdateText.Text = $"Lade Update … {p} %"));
            _saveDone = true;
            _updates.ApplyUpdatesAndRestart(_pendingUpdate);
        }
        catch (Exception ex)
        {
            UpdateText.Text = "Update fehlgeschlagen: " + ex.Message;
            ApplyUpdateButton.IsEnabled = true;
        }
    }

    async void OnUpdateServer(object sender, RoutedEventArgs e)
    {
        if (_con.Jobs.Any(j => j.State == JobState.Running) &&
            MessageBox.Show("Auf dem Server läuft eine Komprimierung – sie wird abgebrochen. Trotzdem aktualisieren?", "Server-Update",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        ServerUpdateButton.IsEnabled = false;
        if (await Call(nameof(AutoCompHub.UpdateServer)))
            UpdateStatus.Text = _con.Config.IsLocal
                ? "Der Server wird aktualisiert – diese App wird dabei beendet, danach bitte neu öffnen."
                : "Der Server wird aktualisiert und ist gleich wieder da.";
        ServerUpdateButton.IsEnabled = true;
    }

    void OnDismissUpdate(object sender, RoutedEventArgs e) => UpdateBar.Visibility = Visibility.Collapsed;

    // ---------- Protokoll ----------

    void InitLogPage()
    {
        LogAreaBox.ItemsSource = new[] { "Alle Bereiche" }.Concat(Log.Areas).ToList();
        LogAreaBox.SelectedIndex = 0;
        LogGrid.ItemsSource = _logView;
        _logView.Filter = o => LogMatches((LogEntry)o);
        _logSearchDelay.Tick += (_, _) => { _logSearchDelay.Stop(); RefreshLog(); };
        _con.LogEntries.CollectionChanged += (_, _) => { if (LogPage.Visibility == Visibility.Visible) UpdateLogCount(); };
        RefreshLog();
    }

    bool LogMatches(LogEntry e)
    {
        if ((int)e.Level < LogLevelBox.SelectedIndex) return false; // Index = Mindest-Stufe
        if (LogAreaBox.SelectedIndex > 0 && e.Area != (string)LogAreaBox.SelectedItem) return false;
        var since = LogPeriodBox.SelectedIndex switch { 0 => DateTime.Today, 1 => DateTime.Today.AddDays(-6), _ => DateTime.MinValue };
        if (e.Time < since) return false;
        var q = LogSearch.Text.Trim();
        return q.Length == 0
               || e.Message.Contains(q, StringComparison.OrdinalIgnoreCase)
               || (e.File?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
               || (e.User?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    void OnLogFilterChanged(object sender, RoutedEventArgs e)
    {
        if (LogGrid is null) return; // während InitializeComponent
        _logSearchDelay.Stop();
        if (sender == LogSearch) _logSearchDelay.Start(); // beim Tippen kurz warten
        else RefreshLog();
    }

    void RefreshLog()
    {
        _logView.Refresh();
        UpdateLogCount();
    }

    void UpdateLogCount() => LogCount.Text = $"{LogGrid.Items.Count} von {_con.LogEntries.Count} Einträgen";

    void OnLogSelected(object sender, SelectionChangedEventArgs e) =>
        LogDetail.Text = LogGrid.SelectedItem is LogEntry l
            ? $"{l.Time:dd.MM.yyyy HH:mm:ss}  ·  {l.Level}  ·  {l.Area}" + (l.User is null ? "" : $"  ·  {l.User}")
              + (l.File is null ? "" : $"\nDatei: {l.File}") + $"\n\n{l.Message}"
            : "";

    void OnLogReset(object sender, RoutedEventArgs e)
    {
        LogSearch.Text = "";
        LogLevelBox.SelectedIndex = 1;
        LogAreaBox.SelectedIndex = 0;
        LogPeriodBox.SelectedIndex = 1;
        RefreshLog();
    }

    void OnShowJobLog(object sender, RoutedEventArgs e)
    {
        var job = (Job)((FrameworkElement)sender).DataContext;
        LogSearch.Text = job.Input;
        LogLevelBox.SelectedIndex = 0; // bei einer einzelnen Datei auch Details zeigen
        LogAreaBox.SelectedIndex = 0;
        LogPeriodBox.SelectedIndex = 2;
        Nav.SelectedIndex = Array.IndexOf(Pages, LogPage);
        RefreshLog();
    }

    // ---------- Statistik ----------

    void OnStatsPeriodChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StatsPage?.Visibility == Visibility.Visible) _ = RefreshStats(); // feuert schon während InitializeComponent
    }

    async Task RefreshStats()
    {
        var since = StatsPeriodBox.SelectedIndex switch
        {
            1 => new DateTime(DateTime.Today.Year, 1, 1),
            2 => DateTime.Today.AddDays(-29),
            3 => DateTime.Today.AddDays(-6),
            _ => DateTime.MinValue,
        };
        StatsDto s;
        try { s = await _con.Hub.InvokeAsync<StatsDto>(nameof(AutoCompHub.GetStats), since); }
        catch (Exception ex) { StatsDbText.Text = "Statistik nicht abrufbar: " + ServerConnection.Clean(ex); return; }
        var t = s.Totals;
        KpiFiles.Text = t.Done == 1 ? "1 Datei" : $"{t.Done} Dateien";
        var other = new[] { (t.Discarded, "verworfen"), (t.Failed, "Fehler"), (t.Canceled, "abgebrochen") }.Where(x => x.Item1 > 0).ToList();
        KpiFilesSub.Text = other.Count > 0 ? string.Join(" · ", other.Select(x => $"{x.Item1} {x.Item2}")) : "ohne Fehler";
        KpiSaved.Text = Stats.Size(t.Saved);
        KpiSavedSub.Text = $"{Stats.Size(t.Before)} → {Stats.Size(t.After)}";
        KpiRatio.Text = t.Before > 0 ? $"{100.0 * t.After / t.Before:0} %" : "–";
        KpiRatioSub.Text = "des Originals";
        KpiTime.Text = Stats.Duration(t.Seconds);
        var runs = t.Done + t.Discarded + t.Failed + t.Canceled;
        KpiTimeSub.Text = runs > 0 ? $"Ø {Stats.Duration(t.Seconds / runs)} pro Datei" : "";

        StatsProfileGrid.ItemsSource = s.ByProfile;
        StatsMonthGrid.ItemsSource = s.ByMonth;
        StatsJobGrid.ItemsSource = s.Recent;
        StatsDbText.Text = $"Gespeichert auf {_con.Info?.Machine} in {Path.Combine(_con.DataPath, "autocomp.db")}";
    }

    // ---------- Benutzer (Administrator) ----------

    async Task RefreshUsers()
    {
        if (await Call<DirectoryConfig>(nameof(AutoCompHub.GetDirectory)) is { } ad) ShowDirectory(ad);
        var selected = (UserGrid.SelectedItem as UserInfo)?.Id;
        var users = await Call<List<UserInfo>>(nameof(AutoCompHub.GetUsers));
        UserGrid.ItemsSource = users;
        UserGrid.SelectedItem = users?.FirstOrDefault(u => u.Id == selected);
        if (UserGrid.SelectedItem is null) OnNewUser(this, new RoutedEventArgs());
    }

    void OnUserSelected(object sender, SelectionChangedEventArgs e)
    {
        if (UserGrid.SelectedItem is not UserInfo u) return;
        UserFormTitle.Text = "Benutzer bearbeiten";
        UserNameBox.Text = u.Name;
        UserNameBox.IsEnabled = false; // kein Umbenennen – das Protokoll verweist per Name
        UserRoleBox.SelectedItem = u.Role;
        UserRoleBox.IsEnabled = UserPasswordBox.IsEnabled = !u.IsDirectory;
        UserPasswordLabel.Text = u.IsDirectory ? "Passwort (verwaltet im AD)" : "Neues Passwort (leer = unverändert)";
        UserPasswordBox.Password = "";
        UserDeleteButton.Visibility = Visibility.Visible;
        UserStatus.Text = u.IsDirectory ? "Löschen meldet den AD-Benutzer ab; bei der nächsten Anmeldung wird er neu angelegt." : "";
    }

    void OnNewUser(object sender, RoutedEventArgs e)
    {
        UserGrid.SelectedItem = null;
        UserFormTitle.Text = "Neuer Benutzer";
        UserNameBox.Text = "";
        UserNameBox.IsEnabled = true;
        UserRoleBox.SelectedItem = Roles.User;
        UserRoleBox.IsEnabled = UserPasswordBox.IsEnabled = true;
        UserPasswordLabel.Text = "Passwort (mind. 8 Zeichen)";
        UserPasswordBox.Password = "";
        UserDeleteButton.Visibility = Visibility.Collapsed;
        UserStatus.Text = "";
    }

    async void OnSaveUser(object sender, RoutedEventArgs e)
    {
        var role = (string)UserRoleBox.SelectedItem;
        var pw = UserPasswordBox.Password;
        var name = UserNameBox.Text.Trim();
        var ok = UserGrid.SelectedItem is UserInfo u
            ? await Call(nameof(AutoCompHub.UpdateUser), u.Id, pw.Length == 0 ? null : pw, role)
            : await Call(nameof(AutoCompHub.CreateUser), name, pw, role);
        if (!ok) return;
        await RefreshUsers();
        UserGrid.SelectedItem = (UserGrid.ItemsSource as List<UserInfo>)?.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        UserStatus.Text = "✓ Gespeichert";
    }

    async void OnDeleteUser(object sender, RoutedEventArgs e)
    {
        if (UserGrid.SelectedItem is not UserInfo u ||
            MessageBox.Show($"Benutzer „{u.Name}“ löschen?", "Benutzer", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        if (await Call(nameof(AutoCompHub.DeleteUser), u.Id)) await RefreshUsers();
    }

    // ---------- Active Directory ----------

    void ShowDirectory(DirectoryConfig c)
    {
        AdEnabled.IsChecked = c.Enabled;
        AdServer.Text = c.Server;
        AdPort.Text = c.Port.ToString();
        AdDomain.Text = c.Domain;
        AdAdminGroup.Text = c.AdminGroup;
        AdUserGroup.Text = c.UserGroup;
        AdBindUser.Text = c.BindUser;
        AdBindPassword.Password = "";
        AdFingerprint.Text = c.Fingerprint;
    }

    DirectoryConfig ReadDirectory() => new(AdEnabled.IsChecked == true, AdServer.Text, int.TryParse(AdPort.Text, out var p) ? p : 636,
        AdDomain.Text, AdAdminGroup.Text, AdUserGroup.Text, AdBindUser.Text,
        AdBindPassword.Password.Length == 0 ? null : AdBindPassword.Password, AdFingerprint.Text);

    /// <summary>Testet; ein noch unbekanntes Zertifikat lässt der Benutzer bestätigen (wie beim ersten Verbinden mit dem Server).</summary>
    async Task<bool> TestDirectory()
    {
        AdStatus.Text = "Teste Verbindung …";
        var r = await Call<DirectoryTest>(nameof(AutoCompHub.TestDirectory), ReadDirectory());
        if (r is null) { AdStatus.Text = ""; return false; }
        if (!r.Ok && !string.IsNullOrEmpty(r.Fingerprint) && r.Fingerprint != AdFingerprint.Text &&
            MessageBox.Show(Protocol.DirectoryCertificateQuestion(r.Fingerprint, AdFingerprint.Text), "Zertifikat des Domänencontrollers",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            AdFingerprint.Text = r.Fingerprint;
            return await TestDirectory();
        }
        AdStatus.Text = (r.Ok ? "✓ " : "✗ ") + r.Message;
        return r.Ok;
    }

    async void OnTestAd(object sender, RoutedEventArgs e) => await TestDirectory();

    async void OnSaveAd(object sender, RoutedEventArgs e)
    {
        if (AdEnabled.IsChecked == true && !await TestDirectory()) return;
        if (await Call<DirectoryConfig>(nameof(AutoCompHub.SaveDirectory), ReadDirectory()) is not { } saved) return;
        ShowDirectory(saved);
        AdStatus.Text = saved.Enabled ? "✓ Gespeichert – Domänenbenutzer können sich jetzt anmelden." : "✓ Gespeichert – Active Directory ist aus.";
    }
}
