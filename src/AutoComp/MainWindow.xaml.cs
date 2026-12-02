using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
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
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "AutoComp",
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip(),
        };
        _tray.ContextMenuStrip.Items.Add("Öffnen", null, (_, _) => ShowFromTray());
        _tray.ContextMenuStrip.Items.Add("Beenden", null, (_, _) => Exit());
        _tray.DoubleClick += (_, _) => ShowFromTray();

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

    void ShowFromTray()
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

    void OnNavigate(object sender, SelectionChangedEventArgs e)
    {
        if (QueuePage is null) return; // während InitializeComponent
        UIElement[] pages = [QueuePage, ProfilesPage, FoldersPage, SettingsPage];
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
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
        UpdatePreview();
    }

    void OnAddProfile(object sender, RoutedEventArgs e)
    {
        var p = new Profile { Engine = Engine.Ffmpeg, Args = "-c:v libx265 -crf 26 -c:a copy" };
        _settings.Profiles.Add(p);
        ProfileList.SelectedItem = p;
    }

    void OnDeleteProfile(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is Profile p) _settings.Profiles.Remove(p);
    }

    void OnPatternChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

    void UpdatePreview()
    {
        if (ProfileList.SelectedItem is not Profile p) return;
        PatternPreview.Text = $"Beispiel: Urlaub.{p.Extensions.Split(',')[0].Trim()} → {Encoder.OutputName(p.RenamePattern, "Urlaub.mkv", p.Name, DateTime.Now)}.{p.OutputExtension.TrimStart('.')}"
                              + "   ·   Platzhalter: {name} {ext} {date} {profile}";
        ArgsHint.Text = p.Engine == Engine.HandBrake
            ? "HandBrakeCLI-Optionen, z.B. --preset \"Fast 1080p30\" oder -e x265 -q 24 --all-audio. Ein-/Ausgabe setzt AutoComp."
            : "ffmpeg-Optionen zwischen Ein- und Ausgabe, z.B. -c:v libx265 -crf 26 -c:a copy. Ein-/Ausgabe setzt AutoComp.";
    }

    // ---------- Ordner ----------

    void OnAddFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Zu überwachenden Ordner wählen" };
        if (dlg.ShowDialog() == true && _settings.Folders.All(f => !f.Path.Equals(dlg.FolderName, StringComparison.OrdinalIgnoreCase)))
            _settings.Folders.Add(new WatchFolder { Path = dlg.FolderName });
        _queue.RestartWatchers();
    }

    void OnRemoveFolder(object sender, RoutedEventArgs e)
    {
        _settings.Folders.Remove((WatchFolder)((FrameworkElement)sender).DataContext);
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
            _pendingUpdate = await _updates.CheckForUpdatesAsync();
            if (_pendingUpdate is null) { UpdateStatus.Text = "AutoComp ist aktuell."; return; }
            UpdateStatus.Text = $"Version {_pendingUpdate.TargetFullRelease.Version} verfügbar.";
            UpdateBar.Message = $"Version {_pendingUpdate.TargetFullRelease.Version} ist verfügbar.";
            UpdateBar.IsOpen = true;
        }
        catch (Exception ex) { UpdateStatus.Text = silent ? "" : "Update-Prüfung fehlgeschlagen: " + ex.Message; }
    }

    async void OnApplyUpdate(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null) return;
        if (_queue.Jobs.Any(j => j.State == JobState.Running) &&
            MessageBox.Show("Laufende Komprimierung wird abgebrochen. Fortfahren?", "Update", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        try
        {
            UpdateBar.Message = "Lade Update …";
            await _updates.DownloadUpdatesAsync(_pendingUpdate, p => Dispatcher.Invoke(() => UpdateBar.Message = $"Lade Update … {p} %"));
            foreach (var j in _queue.Jobs) j.Cts.Cancel();
            _settings.Save();
            _tray.Dispose();
            _updates.ApplyUpdatesAndRestart(_pendingUpdate);
        }
        catch (Exception ex) { UpdateBar.Message = "Update fehlgeschlagen: " + ex.Message; }
    }
}
