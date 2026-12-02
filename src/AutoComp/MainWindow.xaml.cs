using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using Velopack;
using Velopack.Sources;
using Forms = System.Windows.Forms;

namespace AutoComp;

public partial class MainWindow
{
    const string RepoUrl = "https://github.com/itsolutionskrammer/autocomp";

    readonly Settings _settings;
    readonly JobQueue _queue;
    readonly Forms.NotifyIcon _tray;
    readonly UpdateManager _updates = new(new GithubSource(RepoUrl, null, false));
    UpdateInfo? _pendingUpdate;
    bool _exiting;
    readonly ICollectionView _logView = CollectionViewSource.GetDefaultView(Log.Entries);
    readonly DispatcherTimer _logSearchDelay = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public MainWindow(Settings settings)
    {
        InitializeComponent();
        _settings = settings;
        _queue = new JobQueue(settings);

        JobList.ItemsSource = _queue.Jobs;
        _queue.Jobs.CollectionChanged += (_, _) => EmptyHint.Visibility = _queue.Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ProfileList.ItemsSource = settings.Profiles;
        ProfileList.SelectedIndex = 0;
        EngineBox.ItemsSource = Enum.GetValues<Engine>();
        ThemeBox.ItemsSource = Enum.GetValues<AppTheme>();
        FolderList.ItemsSource = settings.Folders;
        FoldersPage.DataContext = SettingsPage.DataContext = settings;
        AutostartSwitch.IsChecked = App.IsAutostart;
        VersionText.Text = $"Version {_updates.CurrentVersion?.ToString() ?? "Entwicklung"}";

        _tray = new Forms.NotifyIcon
        {
            // Kleine Variante aus der ICO statt der hochskalierten EXE-Grafik – scharf im Infobereich
            Icon = new System.Drawing.Icon(Application.GetResourceStream(new Uri("pack://application:,,,/AutoComp;component/Assets/autocomp.ico")).Stream, Forms.SystemInformation.SmallIconSize),
            Text = "AutoComp",
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip(),
        };
        _tray.ContextMenuStrip.Items.Add("Öffnen", null, (_, _) => ShowFromTray());
        _tray.ContextMenuStrip.Items.Add("Beenden", null, (_, _) => Exit());
        _tray.DoubleClick += (_, _) => ShowFromTray();

        InitLogPage();
        Stats.Changed += () => Dispatcher.BeginInvoke(() => { if (StatsPage.Visibility == Visibility.Visible) RefreshStats(); });
        _queue.RestartWatchers();
        _ = CheckUpdates(silent: true);
    }

    // ---------- Fenster / Tray ----------

    protected override void OnClosing(CancelEventArgs e)
    {
        _settings.Save();
        if (_exiting) return;
        e.Cancel = true; // Schließen = in den Tray, Überwachung läuft weiter
        Hide();
        _tray.ShowBalloonTip(2000, "AutoComp", "Läuft im Hintergrund weiter.", Forms.ToolTipIcon.None);
    }

    internal void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    void Exit()
    {
        if (_queue.Jobs.Any(j => j.State == JobState.Running) &&
            MessageBox.Show("Es läuft noch eine Komprimierung. Trotzdem beenden?", "AutoComp", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        foreach (var j in _queue.Jobs) j.Cts.Cancel();
        _exiting = true;
        _tray.Dispose();
        Close();
        Application.Current.Shutdown();
    }

    /// <summary>In der Reihenfolge der Navigationseinträge.</summary>
    UIElement[] Pages => [QueuePage, ProfilesPage, FoldersPage, StatsPage, LogPage, SettingsPage];

    void OnNavigate(object sender, SelectionChangedEventArgs e)
    {
        if (QueuePage is null) return; // während InitializeComponent
        var pages = Pages;
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        if (LogPage.Visibility == Visibility.Visible) UpdateLogCount();
        if (StatsPage.Visibility == Visibility.Visible) RefreshStats();
        _settings.Save();
        _queue.RestartWatchers();
    }

    // ---------- Warteschlange ----------

    void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            Task.Run(() => { foreach (var p in paths) _queue.Add(p); });
    }

    void OnAddFiles(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Videodateien auswählen" };
        if (dlg.ShowDialog() == true) foreach (var f in dlg.FileNames) _queue.Add(f);
    }

    async void OnScan(object sender, RoutedEventArgs e) => await _queue.ScanFolders();

    void OnPause(object sender, RoutedEventArgs e)
    {
        _queue.Paused = !_queue.Paused;
        PauseButton.Content = _queue.Paused ? "Fortsetzen" : "Pausieren";
        PauseButton.Icon = new Wpf.Ui.Controls.SymbolIcon(_queue.Paused ? Wpf.Ui.Controls.SymbolRegular.Play24 : Wpf.Ui.Controls.SymbolRegular.Pause24);
    }

    void OnClearFinished(object sender, RoutedEventArgs e) => _queue.ClearFinished();

    void OnCancelJob(object sender, RoutedEventArgs e) => _queue.Cancel((Job)((FrameworkElement)sender).DataContext);

    // ---------- Profile ----------

    void OnProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        ProfileEditor.DataContext = ProfileList.SelectedItem;
        ProfileEditor.IsEnabled = ProfileList.SelectedItem is not null;
        RefreshPresetUi();
        UpdatePreview();
    }

    void OnEngineChanged(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    void RefreshPresetUi()
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        var has = p.PresetFile.Length > 0;
        PresetChoice.Visibility = RemovePresetButton.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (!has) return;
        var names = HandBrakePreset.ReadFor(p).Select(x => x.Name).ToList();
        PresetFileText.Text = names.Count > 0
            ? $"Datei: {Path.GetFileName(p.PresetFile)} · {names.Count} Preset(s) – verwendet wird:"
            : $"⚠ Preset-Datei fehlt oder ist ungültig: {p.PresetFile} – bitte neu importieren.";
        PresetBox.ItemsSource = names;
        PresetBox.SelectedItem = p.PresetName;
        PresetBox.Visibility = names.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnImportPreset(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        var gui = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HandBrake");
        var dlg = new OpenFileDialog
        {
            Title = "HandBrake-Preset (JSON) auswählen",
            Filter = "HandBrake-Presets (*.json)|*.json|Alle Dateien|*.*",
            InitialDirectory = Directory.Exists(gui) ? gui : "", // dort liegen auch die Presets der HandBrake-GUI (presets.json)
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            HandBrakePreset.Import(p, dlg.FileName);
            _settings.Save();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Log.Warn(Log.Settings, $"Import der Preset-Datei fehlgeschlagen: {dlg.FileName} – {ex.Message}");
            MessageBox.Show($"Die Datei konnte nicht importiert werden:\n{ex.Message}", "HandBrake-Preset", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshPresetUi();
        UpdatePreview();
    }

    void OnRemovePreset(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        p.PresetFile = p.PresetName = "";
        _settings.Save();
        RefreshPresetUi();
        UpdatePreview();
    }

    void OnAddProfile(object sender, RoutedEventArgs e)
    {
        var p = new Profile { Engine = Engine.Ffmpeg, Args = "-c:v libx265 -crf 26 -c:a copy" };
        _settings.Profiles.Add(p);
        ProfileList.SelectedItem = p;
        _settings.Save();
    }

    void OnDeleteProfile(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is Profile p) _settings.Profiles.Remove(p);
        _settings.Save();
    }

    void OnPatternChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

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

    void OnAddFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Zu überwachenden Ordner wählen" };
        if (dlg.ShowDialog() == true && _settings.Folders.All(f => !f.Path.Equals(dlg.FolderName, StringComparison.OrdinalIgnoreCase)))
            _settings.Folders.Add(new WatchFolder { Path = dlg.FolderName });
        _settings.Save();
        _queue.RestartWatchers();
    }

    void OnRemoveFolder(object sender, RoutedEventArgs e)
    {
        _settings.Folders.Remove((WatchFolder)((FrameworkElement)sender).DataContext);
        _settings.Save();
        _queue.RestartWatchers();
    }

    void OnPickOutput(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Ausgabeordner wählen" };
        if (dlg.ShowDialog() == true) OutputBox.Text = _settings.OutputFolder = dlg.FolderName;
    }

    // ---------- Einstellungen ----------

    void OnPickHandBrake(object sender, RoutedEventArgs e) => PickExe("HandBrakeCLI.exe", p => _settings.HandBrakePath = p);
    void OnPickFfmpeg(object sender, RoutedEventArgs e) => PickExe("ffmpeg.exe", p => _settings.FfmpegPath = p);

    void PickExe(string name, Action<string> set)
    {
        var dlg = new OpenFileDialog { Filter = $"{name}|{name}", Title = $"{name} auswählen" };
        if (dlg.ShowDialog() != true) return;
        set(dlg.FileName);
        RefreshSettingsPage();
    }

    async void OnDownloadTools(object sender, RoutedEventArgs e)
    {
        DownloadButton.IsEnabled = false;
        try
        {
            await Tools.DownloadAll(_settings, new Progress<string>(s => DownloadStatus.Text = s));
            _settings.Save();
            RefreshSettingsPage();
        }
        catch (Exception ex) { DownloadStatus.Text = "Fehler: " + ex.Message; }
        finally { DownloadButton.IsEnabled = true; }
    }

    void RefreshSettingsPage()
    {
        SettingsPage.DataContext = null;
        SettingsPage.DataContext = _settings;
    }

    void OnAutostart(object sender, RoutedEventArgs e) => App.SetAutostart(AutostartSwitch.IsChecked == true);

    void OnThemeChanged(object sender, SelectionChangedEventArgs e) => App.ApplyTheme(_settings.Theme);

    // ---------- Updates (Velopack + GitHub Releases) ----------

    void OnCheckUpdates(object sender, RoutedEventArgs e) => _ = CheckUpdates(silent: false);

    async Task CheckUpdates(bool silent)
    {
        if (!_updates.IsInstalled)
        {
            if (!silent) UpdateStatus.Text = "Updates nur in der installierten Version verfügbar.";
            return;
        }
        try
        {
            UpdateStatus.Text = "Suche …";
            Log.Detail(Log.Update, $"Suche nach Updates ({RepoUrl})");
            _pendingUpdate = await _updates.CheckForUpdatesAsync();
            if (_pendingUpdate is null)
            {
                UpdateStatus.Text = "AutoComp ist aktuell.";
                Log.Info(Log.Update, $"Keine neuere Version gefunden (installiert: {_updates.CurrentVersion})");
                return;
            }
            UpdateStatus.Text = $"Version {_pendingUpdate.TargetFullRelease.Version} verfügbar.";
            Log.Info(Log.Update, $"Update verfügbar: {_updates.CurrentVersion} → {_pendingUpdate.TargetFullRelease.Version}");
            UpdateText.Text = $"Update verfügbar: Version {_pendingUpdate.TargetFullRelease.Version}";
            UpdateBar.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = silent ? "" : "Update-Prüfung fehlgeschlagen: " + ex.Message;
            Log.Warn(Log.Update, "Update-Prüfung fehlgeschlagen: " + ex.Message);
        }
    }

    async void OnApplyUpdate(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null) return;
        if (_queue.Jobs.Any(j => j.State == JobState.Running) &&
            MessageBox.Show("Laufende Komprimierung wird abgebrochen. Fortfahren?", "Update", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        try
        {
            ApplyUpdateButton.IsEnabled = false;
            UpdateText.Text = "Lade Update …";
            Log.Info(Log.Update, $"Lade Version {_pendingUpdate.TargetFullRelease.Version} herunter");
            await _updates.DownloadUpdatesAsync(_pendingUpdate, p => Dispatcher.Invoke(() => UpdateText.Text = $"Lade Update … {p} %"));
            foreach (var j in _queue.Jobs) j.Cts.Cancel();
            _settings.Save();
            _tray.Dispose();
            Log.Info(Log.Update, $"Installiere Version {_pendingUpdate.TargetFullRelease.Version} und starte neu");
            _updates.ApplyUpdatesAndRestart(_pendingUpdate);
        }
        catch (Exception ex)
        {
            Log.Error(Log.Update, "Update fehlgeschlagen: " + ex.Message);
            UpdateText.Text = "Update fehlgeschlagen: " + ex.Message;
            ApplyUpdateButton.IsEnabled = true;
        }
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
        Log.Entries.CollectionChanged += (_, _) => { if (LogPage.Visibility == Visibility.Visible) UpdateLogCount(); };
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
               || (e.File?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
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

    void UpdateLogCount() => LogCount.Text = $"{LogGrid.Items.Count} von {Log.Entries.Count} Einträgen";

    void OnLogSelected(object sender, SelectionChangedEventArgs e) =>
        LogDetail.Text = LogGrid.SelectedItem is LogEntry l
            ? $"{l.Time:dd.MM.yyyy HH:mm:ss}  ·  {l.Level}  ·  {l.Area}" + (l.File is null ? "" : $"\nDatei: {l.File}") + $"\n\n{l.Message}"
            : "";

    void OnLogReset(object sender, RoutedEventArgs e)
    {
        LogSearch.Text = "";
        LogLevelBox.SelectedIndex = 1;
        LogAreaBox.SelectedIndex = 0;
        LogPeriodBox.SelectedIndex = 1;
        RefreshLog();
    }

    void OnOpenLogFolder(object sender, RoutedEventArgs e) => Process.Start("explorer.exe", Db.Dir);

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
        if (StatsPage?.Visibility == Visibility.Visible) RefreshStats(); // feuert schon während InitializeComponent
    }

    void RefreshStats()
    {
        var since = StatsPeriodBox.SelectedIndex switch
        {
            1 => new DateTime(DateTime.Today.Year, 1, 1),
            2 => DateTime.Today.AddDays(-29),
            3 => DateTime.Today.AddDays(-6),
            _ => DateTime.MinValue,
        };
        var t = Stats.Totals(since);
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

        StatsProfileGrid.ItemsSource = Stats.ByProfile(since);
        StatsMonthGrid.ItemsSource = Stats.ByMonth(since);
        StatsJobGrid.ItemsSource = Stats.Recent(since);
        StatsDbText.Text = $"Gespeichert in {Db.FilePath}";
    }
}
