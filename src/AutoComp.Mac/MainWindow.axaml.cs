using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AutoComp.Client;
using AutoComp.Server;
using Microsoft.AspNetCore.SignalR.Client;
using Velopack;
using Velopack.Sources;

namespace AutoComp.Mac;

/// <summary>Gleiche Seiten wie die Windows-App; alles läuft auf dem Server, hier nur Anzeige und Befehle über <see cref="ServerConnection"/>.</summary>
public partial class MainWindow : Window
{
    readonly ServerConnection _con = null!;
    readonly UpdateManager _updates = new(new GithubSource(Protocol.RepoUrl, null, false));
    UpdateInfo? _pendingUpdate;
    readonly DispatcherTimer _logRefresh = new() { Interval = TimeSpan.FromMilliseconds(300) };
    bool _saveDone, _binding;

    /// <summary>Fenster wurde für eine neue Anmeldung geschlossen (Abmelden, abgelaufen).</summary>
    public bool WantsRelogin { get; private set; }

    Settings S => _con.Settings;

    public MainWindow() => InitializeComponent(); // für den XAML-Designer

    public MainWindow(ServerConnection con)
    {
        InitializeComponent(); // Auswahl-Handler feuern schon hier – sie prüfen _con auf null
        _con = con;

        JobList.ItemsSource = con.Jobs;
        con.Jobs.CollectionChanged += (_, _) => EmptyHint.IsVisible = con.Jobs.Count == 0;
        EngineBox.ItemsSource = Enum.GetValues<Engine>();
        GpuBox.ItemsSource = Enum.GetValues<GpuCodec>();
        ThemeBox.ItemsSource = Enum.GetValues<AppTheme>();
        ThemeBox.SelectedItem = con.Config.Theme;
        UserRoleBox.ItemsSource = new[] { Roles.User, Roles.Admin };
        FingerprintText.Text = con.Config.Fingerprint;
        LogAreaBox.ItemsSource = new[] { "Alle Bereiche" }.Concat(Log.Areas).ToList();
        LogAreaBox.SelectedIndex = 0;
        _logRefresh.Tick += (_, _) => { _logRefresh.Stop(); RefreshLog(); };
        _metricsTimer.Tick += async (_, _) => await RefreshMetrics();
        con.LogEntries.CollectionChanged += (_, _) => { if (LogPage.IsVisible) _logRefresh.Start(); };

        con.SettingsReplaced += BindSettings;
        con.Loaded += OnServerLoaded;
        con.ConnectionChanged += UpdateConnectionUi;
        con.PausedChanged += () => PauseButton.Content = _con.Paused ? "Fortsetzen" : "Pausieren";
        con.StatsChanged += () => { if (StatsPage.IsVisible) _ = RefreshStats(); };
        con.ToolsProgress += s => DownloadStatus.Text = s;
        con.ServerUpdating += v =>
        {
            _serverUpdating = true;
            UpdateText.Text = $"Der Server wird auf Version {v} aktualisiert und startet neu …";
            ApplyUpdateButton.IsVisible = false;
            UpdateBar.IsVisible = true;
        };
        UpdateConnectionUi();
        Opened += async (_, _) => await ConnectLoop();
        Closed += (_, _) => _ = _con.Hub.DisposeAsync();
    }

    // ---------- Verbindung ----------

    async Task ConnectLoop()
    {
        while (IsVisible)
            try
            {
                await _con.Connect();
                return;
            }
            catch (UnauthorizedAccessException) { Relogin(); return; }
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
        ConnectionBar.IsVisible = !connected;
        if (!connected) ConnectionBarText.Text = $"Keine Verbindung zum Server {_con.Config.Address} – verbinde …";
        else if (_serverUpdating) // wieder verbunden = der Server läuft mit der neuen Version
        {
            _serverUpdating = false;
            UpdateBar.IsVisible = false;
            ApplyUpdateButton.IsVisible = true;
        }
    }

    bool _serverUpdating;

    void OnServerLoaded()
    {
        var info = _con.Info!;
        var me = _con.Me!;
        UsersNav.IsVisible = _con.IsAdmin;
        if (!_con.IsAdmin && UsersPage.IsVisible) Nav.SelectedIndex = 0;
        foreach (var c in new Control[] { HandBrakeBox, FfmpegBox, PickHandBrakeButton, PickFfmpegButton, DownloadButton }) c.IsEnabled = _con.IsAdmin;
        ToolsHint.IsVisible = !_con.IsAdmin;
        _ = LoadGpuInfo();
        FooterText.Text = $"{info.Machine}\n{me.Name} · {me.Role}";
        ConnectionText.Text = $"Server „{info.Machine}“ ({_con.Config.BaseUri.Authority}) · angemeldet als {me.Name} ({me.Role})";
        VersionText.Text = $"Diese App: {_updates.CurrentVersion?.ToString() ?? "Entwicklung"} · Server: {info.Version}";
        if (info.Protocol != Protocol.Version)
        {
            UpdateText.Text = $"Der Server hat AutoComp {info.Version} – diese App passt nicht dazu. Bitte aktualisieren.";
            UpdateBar.IsVisible = true;
        }
        RefreshLog();
        if (StatsPage.IsVisible) _ = RefreshStats();
        if (UsersPage.IsVisible) _ = RefreshUsers();
        _ = CheckUpdates(silent: true);
    }

    /// <summary>Settings meldet keine Änderungen (nur Profile/Ordner) – die übrigen Felder werden hier gesetzt und beim Bearbeiten zurückgeschrieben.</summary>
    void BindSettings()
    {
        _binding = true;
        var selected = (ProfileList.SelectedItem as Profile)?.Id;
        ProfileList.ItemsSource = S.Profiles;
        ProfileList.SelectedItem = S.Profiles.FirstOrDefault(p => p.Id == selected) ?? S.Profiles.FirstOrDefault();
        FolderList.ItemsSource = S.Folders;
        OutputBox.Text = S.OutputFolder;
        DeleteOriginalSwitch.IsChecked = S.DeleteOriginal;
        DiscardSwitch.IsChecked = S.DiscardIfLarger;
        MinSizeBox.Value = (decimal)S.MinSizeMb;
        HandBrakeBox.Text = S.HandBrakePath;
        FfmpegBox.Text = S.FfmpegPath;
        _binding = false;
    }

    void OnOutputEdited(object? sender, RoutedEventArgs e)
    {
        if (_binding || _con is null) return;
        S.OutputFolder = OutputBox.Text?.Trim() ?? "";
        S.DeleteOriginal = DeleteOriginalSwitch.IsChecked == true;
        S.DiscardIfLarger = DiscardSwitch.IsChecked == true;
        S.MinSizeMb = (double)(MinSizeBox.Value ?? 0);
    }

    void OnToolsEdited(object? sender, RoutedEventArgs e)
    {
        if (_binding || _con is null) return;
        S.HandBrakePath = HandBrakeBox.Text?.Trim() ?? "";
        S.FfmpegPath = FfmpegBox.Text?.Trim() ?? "";
    }

    void OnRelogin(object? sender, RoutedEventArgs e) => Relogin();

    async void OnLogout(object? sender, RoutedEventArgs e)
    {
        await Call("Logout");
        _con.Config.Token = null;
        _con.Config.Save();
        Relogin();
    }

    /// <summary>Fenster schließen – die App zeigt danach die Anmeldung.</summary>
    void Relogin()
    {
        WantsRelogin = true;
        _saveDone = true;
        Close();
    }

    /// <summary>Hub-Aufruf mit Meldung statt Ausnahme; false bei Fehler.</summary>
    async Task<bool> Call(string method, params object?[] args)
    {
        try
        {
            await _con.Hub.InvokeCoreAsync(method, args);
            return true;
        }
        catch (Exception ex)
        {
            await Dialog.Show(this, ServerConnection.Clean(ex));
            return false;
        }
    }

    async Task<T?> Call<T>(string method, params object?[] args)
    {
        try { return await _con.Hub.InvokeCoreAsync<T>(method, args); }
        catch (Exception ex)
        {
            await Dialog.Show(this, ServerConnection.Clean(ex));
            return default;
        }
    }

    async Task Save()
    {
        if (_con is null) return;
        OnOutputEdited(null, new RoutedEventArgs());
        OnToolsEdited(null, new RoutedEventArgs());
        if (await _con.SaveSettings() is { } error) await Dialog.Show(this, error, "Einstellungen");
    }

    // ---------- Fenster ----------

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_saveDone) return;
        e.Cancel = true; // erst ungespeicherte Änderungen zum Server schicken
        _saveDone = true;
        await Save();
        Close();
    }

    /// <summary>In der Reihenfolge der Navigationseinträge.</summary>
    Control[] Pages => [QueuePage, ProfilesPage, FoldersPage, StatsPage, LoadPage, LogPage, UsersPage, SettingsPage];

    async void OnNavigate(object? sender, SelectionChangedEventArgs e)
    {
        if (_con is null || SettingsPage is null || Nav.SelectedIndex < 0) return; // während InitializeComponent (Seiten noch nicht erzeugt)
        var pages = Pages;
        for (var i = 0; i < pages.Length; i++) pages[i].IsVisible = i == Nav.SelectedIndex;
        _metricsTimer.IsEnabled = LoadPage.IsVisible;
        await Save();
        if (LogPage.IsVisible) RefreshLog();
        if (StatsPage.IsVisible) await RefreshStats();
        if (LoadPage.IsVisible) await RefreshMetrics();
        if (UsersPage.IsVisible) await RefreshUsers();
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
            MetricsCharts.IsVisible = false;
            return;
        }
        DrawMetrics();
    }

    void OnChartSize(object? sender, SizeChangedEventArgs e) => DrawMetrics();

    void DrawMetrics()
    {
        if (_metrics is not { } m) return;
        var s = m.Samples;
        var last = s.LastOrDefault();
        MetricsInfo.Text = m.Note ?? $"Server {_con.Info?.Machine} · letzte Stunde, alle {MetricsDto.IntervalSeconds} s · {m.Cores} Kerne"
                                     + (s.Count < 2 ? " · sammelt gerade erste Werte …" : "");
        MetricsCharts.IsVisible = m.Note is null;
        CpuNow.Text = last is null ? "–" : $"{last.Cpu:0} %";
        MemNow.Text = last is null ? "–" : $"{last.Memory:0} %";
        MemSub.Text = last is null ? "" : $"{Chart.Gb(m.MemoryTotal * last.Memory / 100)} von {Chart.Gb(m.MemoryTotal)} belegt";
        var netMax = Chart.NetMax(s.Select(x => Math.Max(x.NetIn, x.NetOut)));
        NetNow.Text = last is null ? "–" : $"↓ {Chart.Rate(last.NetIn)}   ↑ {Chart.Rate(last.NetOut)}";
        NetSub.Text = $"0 – {Chart.Rate(netMax)} · blau empfangen, orange gesendet";
        TempCard.Opacity = s.Any(x => x.Temp is not null) ? 1 : 0; // Platz behalten, damit die Kacheln nicht springen
        TempNow.Text = last?.Temp is { } t ? $"{t:0} °C" : "–";
        Draw(CpuLine, s.Select(x => x.Cpu), 100);
        Draw(MemLine, s.Select(x => x.Memory), 100);
        Draw(NetInLine, s.Select(x => x.NetIn), netMax);
        Draw(NetOutLine, s.Select(x => x.NetOut), netMax);
        Draw(TempLine, s.Select(x => x.Temp ?? 0), 100);
        DiskList.ItemsSource = m.Disks;
        DiskEmpty.IsVisible = m.Disks.Count == 0;
    }

    static void Draw(Avalonia.Controls.Shapes.Polyline line, IEnumerable<double> values, double max)
    {
        var area = ((Control)line.Parent!).Bounds;
        line.Points = Chart.Points(values.ToList(), max, area.Width, area.Height).Select(p => new Avalonia.Point(p.X, p.Y)).ToList();
    }

    // ---------- Warteschlange ----------

    async void OnAddFiles(object? sender, RoutedEventArgs e)
    {
        if (await RemoteBrowser.Show(this, _con, RemoteBrowser.Mode.Files, "Videodateien oder Ordner auf dem Server") is { } paths)
            await Call("Add", [paths.ToArray()]);
    }

    async void OnScan(object? sender, RoutedEventArgs e) => await Call("Scan");
    async void OnPause(object? sender, RoutedEventArgs e) => await Call("SetPaused", !_con.Paused);
    async void OnClearFinished(object? sender, RoutedEventArgs e) => await Call("ClearFinished");
    async void OnCancelJob(object? sender, RoutedEventArgs e) => await Call("Cancel", ((Job)((Control)sender!).DataContext!).Id);

    // ---------- Profile ----------

    void OnProfileSelected(object? sender, SelectionChangedEventArgs e)
    {
        ProfileEditor.DataContext = ProfileList.SelectedItem;
        ProfileEditor.IsEnabled = ProfileList.SelectedItem is not null;
        _ = RefreshPresetUi();
        UpdatePreview();
    }

    void OnEngineChanged(object? sender, SelectionChangedEventArgs e) => UpdatePreview();
    void OnPatternChanged(object? sender, TextChangedEventArgs e) => UpdatePreview();

    async Task RefreshPresetUi()
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        var has = p.PresetFile.Length > 0;
        PresetChoice.IsVisible = RemovePresetButton.IsVisible = has;
        if (!has) return;
        List<string> names;
        try { names = await _con.Hub.InvokeAsync<List<string>>("PresetNames", p.Id); }
        catch (Exception) { names = []; } // z.B. Profil noch nicht gespeichert
        if (ProfileList.SelectedItem != p) return; // inzwischen anderes Profil gewählt
        PresetFileText.Text = names.Count > 0
            ? $"Datei: {ServerPath.FileName(p.PresetFile)} · {names.Count} Preset(s) – verwendet wird:"
            : $"⚠ Preset-Datei fehlt auf dem Server oder ist ungültig: {p.PresetFile} – bitte neu importieren.";
        PresetBox.ItemsSource = names;
        PresetBox.SelectedItem = p.PresetName;
        PresetBox.IsVisible = names.Count > 0;
    }


    async void OnImportPreset(object? sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "HandBrake-Preset (JSON) auswählen", // Datei von diesem Mac – der Server legt eine eigene Kopie an
            FileTypeFilter = [new FilePickerFileType("HandBrake-Presets") { Patterns = ["*.json"] }, FilePickerFileTypes.All],
        });
        if (files is not [var file]) return;
        string content;
        try
        {
            await using var stream = await file.OpenReadAsync();
            content = await new StreamReader(stream).ReadToEndAsync();
        }
        catch (IOException ex) { await Dialog.Show(this, ex.Message, "HandBrake-Preset"); return; }
        await Save(); // der Server kennt das Profil erst nach dem Speichern
        await Call("ImportPreset", p.Id, file.Name, content);
    }

    async void OnRemovePreset(object? sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        p.PresetFile = p.PresetName = "";
        await Save();
        await RefreshPresetUi();
        UpdatePreview();
    }

    async void OnAddProfile(object? sender, RoutedEventArgs e)
    {
        var p = new Profile { Engine = Engine.Ffmpeg, Args = "-c:v libx265 -crf 26 -c:a copy" };
        S.Profiles.Add(p);
        ProfileList.SelectedItem = p;
        await Save();
    }

    async void OnDeleteProfile(object? sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is Profile p) S.Profiles.Remove(p);
        await Save();
    }

    async Task LoadGpuInfo()
    {
        GpuHint.Text = "Grafikkarte des Servers wird geprüft …";
        try { GpuHint.Text = "Auf dem Server: " + await _con.Hub.InvokeAsync<string>("GpuInfo"); }
        catch (Exception) { GpuHint.Text = ""; } // älterer Server
    }

    void UpdatePreview()
    {
        if (ProfileList.SelectedItem is not Profile p || PatternPreview is null) return;
        PresetCard.IsVisible = p.Engine == Engine.HandBrake;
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

    async void OnAddFolder(object? sender, RoutedEventArgs e)
    {
        if (await RemoteBrowser.Show(this, _con, RemoteBrowser.Mode.Folder, "Zu überwachenden Ordner auf dem Server wählen") is not [var folder]) return;
        if (S.Folders.All(f => !f.Path.Equals(folder, StringComparison.OrdinalIgnoreCase)))
            S.Folders.Add(new WatchFolder { Path = folder });
        await Save();
    }

    async void OnRemoveFolder(object? sender, RoutedEventArgs e)
    {
        S.Folders.Remove((WatchFolder)((Control)sender!).DataContext!);
        await Save();
    }

    async void OnPickOutput(object? sender, RoutedEventArgs e)
    {
        if (await RemoteBrowser.Show(this, _con, RemoteBrowser.Mode.Folder, "Ausgabeordner auf dem Server wählen", S.OutputFolder) is [var folder])
            OutputBox.Text = S.OutputFolder = folder;
    }

    // ---------- Einstellungen ----------

    void OnPickHandBrake(object? sender, RoutedEventArgs e) => _ = PickExe("HandBrakeCLI", S.HandBrakePath, HandBrakeBox);
    void OnPickFfmpeg(object? sender, RoutedEventArgs e) => _ = PickExe("ffmpeg", S.FfmpegPath, FfmpegBox);

    async Task PickExe(string name, string current, TextBox box)
    {
        var dir = current.Length > 0 ? ServerPath.Parent(current) : null;
        if (await RemoteBrowser.Show(this, _con, RemoteBrowser.Mode.File, $"{name} auf dem Server auswählen", dir, name) is not [var file]) return;
        box.Text = file;
        OnToolsEdited(box, new RoutedEventArgs());
    }

    async void OnDownloadTools(object? sender, RoutedEventArgs e)
    {
        DownloadButton.IsEnabled = false;
        await Save();
        await Call("DownloadTools"); // Fortschritt kommt über ToolsProgress, neue Pfade über SettingsChanged
        DownloadButton.IsEnabled = true;
    }

    void OnThemeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ThemeBox.SelectedItem is not AppTheme theme || _con is null || theme == _con.Config.Theme) return;
        _con.Config.Theme = theme;
        _con.Config.Save();
        App.ApplyTheme(theme);
    }

    // ---------- Updates ----------

    void OnCheckUpdates(object? sender, RoutedEventArgs e) => _ = CheckUpdates(silent: false);

    async Task CheckUpdates(bool silent)
    {
        var status = new List<string>();
        if (_con.IsAdmin)
        {
            var v = silent ? await TryCheckServer() : await Call<string?>("CheckServerUpdate");
            ServerUpdateButton.IsVisible = v is not null;
            if (v is not null) ServerUpdateButton.Content = $"Server auf {v} aktualisieren";
            status.Add(v is null ? "Server ist aktuell." : $"Server: Version {v} verfügbar.");
        }
        if (!_updates.IsInstalled) status.Add("Updates der App nur in der installierten Version.");
        else
            try
            {
                _pendingUpdate = await _updates.CheckForUpdatesAsync();
                status.Add(_pendingUpdate is null ? "Die App ist aktuell." : $"App: Version {_pendingUpdate.TargetFullRelease.Version} verfügbar.");
                if (_pendingUpdate is not null)
                {
                    UpdateText.Text = $"Update der App verfügbar: Version {_pendingUpdate.TargetFullRelease.Version}";
                    ApplyUpdateButton.IsVisible = true;
                    UpdateBar.IsVisible = true;
                }
            }
            catch (Exception ex) { status.Add("Update-Prüfung fehlgeschlagen: " + ex.Message); }
        if (!silent || _pendingUpdate is not null) UpdateStatus.Text = string.Join(" ", status);

        async Task<string?> TryCheckServer()
        {
            try { return await _con.Hub.InvokeAsync<string?>("CheckServerUpdate"); }
            catch (Exception) { return null; }
        }
    }

    async void OnApplyUpdate(object? sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null) return;
        try
        {
            ApplyUpdateButton.IsEnabled = false;
            UpdateText.Text = "Lade Update …";
            await Save();
            await _updates.DownloadUpdatesAsync(_pendingUpdate, p => Dispatcher.UIThread.Post(() => UpdateText.Text = $"Lade Update … {p} %"));
            _saveDone = true;
            _updates.ApplyUpdatesAndRestart(_pendingUpdate);
        }
        catch (Exception ex)
        {
            UpdateText.Text = "Update fehlgeschlagen: " + ex.Message;
            ApplyUpdateButton.IsEnabled = true;
        }
    }

    async void OnUpdateServer(object? sender, RoutedEventArgs e)
    {
        if (_con.Jobs.Any(j => j.State == JobState.Running) &&
            !await Dialog.Ask(this, "Auf dem Server läuft eine Komprimierung – sie wird abgebrochen. Trotzdem aktualisieren?", "Server-Update"))
            return;
        ServerUpdateButton.IsEnabled = false;
        if (await Call("UpdateServer")) UpdateStatus.Text = "Der Server wird aktualisiert und ist gleich wieder da.";
        ServerUpdateButton.IsEnabled = true;
    }

    void OnDismissUpdate(object? sender, RoutedEventArgs e) => UpdateBar.IsVisible = false;

    // ---------- Protokoll ----------

    bool LogMatches(LogEntry e)
    {
        if ((int)e.Level < LogLevelBox.SelectedIndex) return false; // Index = Mindest-Stufe
        if (LogAreaBox.SelectedIndex > 0 && e.Area != (string?)LogAreaBox.SelectedItem) return false;
        var since = LogPeriodBox.SelectedIndex switch { 0 => DateTime.Today, 1 => DateTime.Today.AddDays(-6), _ => DateTime.MinValue };
        if (e.Time < since) return false;
        var q = LogSearch.Text?.Trim() ?? "";
        return q.Length == 0
               || e.Message.Contains(q, StringComparison.OrdinalIgnoreCase)
               || (e.File?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
               || (e.User?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    void OnLogFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_con is not null) RefreshLog();
    }

    void OnLogSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_con is null) return;
        _logRefresh.Stop();
        _logRefresh.Start(); // beim Tippen kurz warten
    }

    void RefreshLog()
    {
        var items = _con.LogEntries.Where(LogMatches).ToList();
        LogList.ItemsSource = items;
        LogCount.Text = $"{items.Count} von {_con.LogEntries.Count} Einträgen";
    }

    void OnLogSelected(object? sender, SelectionChangedEventArgs e) =>
        LogDetail.Text = LogList.SelectedItem is LogEntry l
            ? $"{l.Time:dd.MM.yyyy HH:mm:ss}  ·  {l.Level}  ·  {l.Area}" + (l.User is null ? "" : $"  ·  {l.User}")
              + (l.File is null ? "" : $"\nDatei: {l.File}") + $"\n\n{l.Message}"
            : "";

    void OnLogReset(object? sender, RoutedEventArgs e)
    {
        LogSearch.Text = "";
        LogLevelBox.SelectedIndex = 1;
        LogAreaBox.SelectedIndex = 0;
        LogPeriodBox.SelectedIndex = 1;
        RefreshLog();
    }

    void OnShowJobLog(object? sender, RoutedEventArgs e)
    {
        var job = (Job)((Control)sender!).DataContext!;
        LogSearch.Text = job.Input;
        LogLevelBox.SelectedIndex = 0; // bei einer einzelnen Datei auch Details zeigen
        LogAreaBox.SelectedIndex = 0;
        LogPeriodBox.SelectedIndex = 2;
        Nav.SelectedIndex = Array.IndexOf(Pages, LogPage);
        RefreshLog();
    }

    // ---------- Statistik ----------

    void OnStatsPeriodChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_con is not null && StatsPage.IsVisible) _ = RefreshStats();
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
        try { s = await _con.Hub.InvokeAsync<StatsDto>("GetStats", since); }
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
        StatsProfileList.ItemsSource = s.ByProfile;
        StatsMonthList.ItemsSource = s.ByMonth;
        StatsJobList.ItemsSource = s.Recent;
        StatsDbText.Text = $"Gespeichert auf {_con.Info?.Machine} in {_con.DataPath}\\autocomp.db";
    }

    // ---------- Benutzer (Administrator) ----------

    async Task RefreshUsers()
    {
        if (await Call<DirectoryConfig>("GetDirectory") is { } ad) ShowDirectory(ad);
        var selected = (UserList.SelectedItem as UserInfo)?.Id;
        var users = await Call<List<UserInfo>>("GetUsers");
        UserList.ItemsSource = users;
        UserList.SelectedItem = users?.FirstOrDefault(u => u.Id == selected);
        if (UserList.SelectedItem is null) OnNewUser(this, new RoutedEventArgs());
    }

    void OnUserSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (UserList.SelectedItem is not UserInfo u) return;
        UserFormTitle.Text = "Benutzer bearbeiten";
        UserNameBox.Text = u.Name;
        UserNameBox.IsEnabled = false; // kein Umbenennen – das Protokoll verweist per Name
        UserRoleBox.SelectedItem = u.Role;
        UserRoleBox.IsEnabled = UserPasswordBox.IsEnabled = !u.IsDirectory;
        UserPasswordLabel.Text = u.IsDirectory ? "Passwort (verwaltet im AD)" : "Neues Passwort (leer = unverändert)";
        UserPasswordBox.Text = "";
        UserDeleteButton.IsVisible = true;
        UserStatus.Text = u.IsDirectory ? "Löschen meldet den AD-Benutzer ab; bei der nächsten Anmeldung wird er neu angelegt." : "";
    }

    void OnNewUser(object? sender, RoutedEventArgs e)
    {
        UserList.SelectedItem = null;
        UserFormTitle.Text = "Neuer Benutzer";
        UserNameBox.Text = "";
        UserNameBox.IsEnabled = true;
        UserRoleBox.SelectedItem = Roles.User;
        UserRoleBox.IsEnabled = UserPasswordBox.IsEnabled = true;
        UserPasswordLabel.Text = "Passwort (mind. 8 Zeichen)";
        UserPasswordBox.Text = "";
        UserDeleteButton.IsVisible = false;
        UserStatus.Text = "";
    }

    async void OnSaveUser(object? sender, RoutedEventArgs e)
    {
        var role = (string?)UserRoleBox.SelectedItem ?? Roles.User;
        var pw = UserPasswordBox.Text ?? "";
        var name = UserNameBox.Text?.Trim() ?? "";
        var ok = UserList.SelectedItem is UserInfo u
            ? await Call("UpdateUser", u.Id, pw.Length == 0 ? null : pw, role)
            : await Call("CreateUser", name, pw, role);
        if (!ok) return;
        await RefreshUsers();
        UserList.SelectedItem = (UserList.ItemsSource as List<UserInfo>)?.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        UserStatus.Text = "✓ Gespeichert";
    }

    async void OnDeleteUser(object? sender, RoutedEventArgs e)
    {
        if (UserList.SelectedItem is not UserInfo u || !await Dialog.Ask(this, $"Benutzer „{u.Name}“ löschen?", "Benutzer")) return;
        if (await Call("DeleteUser", u.Id)) await RefreshUsers();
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
        AdBindPassword.Text = "";
        AdFingerprint.Text = c.Fingerprint;
    }

    DirectoryConfig ReadDirectory() => new(AdEnabled.IsChecked == true, AdServer.Text ?? "", int.TryParse(AdPort.Text, out var p) ? p : 636,
        AdDomain.Text ?? "", AdAdminGroup.Text ?? "", AdUserGroup.Text ?? "", AdBindUser.Text ?? "",
        string.IsNullOrEmpty(AdBindPassword.Text) ? null : AdBindPassword.Text, AdFingerprint.Text ?? "");

    /// <summary>Testet; ein noch unbekanntes Zertifikat lässt der Benutzer bestätigen (wie beim ersten Verbinden mit dem Server).</summary>
    async Task<bool> TestDirectory()
    {
        AdStatus.Text = "Teste Verbindung …";
        var r = await Call<DirectoryTest>("TestDirectory", ReadDirectory());
        if (r is null) { AdStatus.Text = ""; return false; }
        if (!r.Ok && !string.IsNullOrEmpty(r.Fingerprint) && r.Fingerprint != AdFingerprint.Text &&
            await Dialog.Ask(this, Protocol.DirectoryCertificateQuestion(r.Fingerprint, AdFingerprint.Text ?? ""), "Zertifikat des Domänencontrollers"))
        {
            AdFingerprint.Text = r.Fingerprint;
            return await TestDirectory();
        }
        AdStatus.Text = (r.Ok ? "✓ " : "✗ ") + r.Message;
        return r.Ok;
    }

    async void OnTestAd(object? sender, RoutedEventArgs e) => await TestDirectory();

    async void OnSaveAd(object? sender, RoutedEventArgs e)
    {
        if (AdEnabled.IsChecked == true && !await TestDirectory()) return;
        if (await Call<DirectoryConfig>("SaveDirectory", ReadDirectory()) is not { } saved) return;
        ShowDirectory(saved);
        AdStatus.Text = saved.Enabled ? "✓ Gespeichert – Domänenbenutzer können sich jetzt anmelden." : "✓ Gespeichert – Active Directory ist aus.";
    }
}
