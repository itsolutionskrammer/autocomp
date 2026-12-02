using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace AutoComp;

public partial class SetupWizard
{
    readonly Settings _settings;
    int _step;

    public SetupWizard(Settings settings, bool firstRun)
    {
        InitializeComponent();
        _settings = settings;
        // Erneuter Aufruf: vorhandene Einstellungen anzeigen statt überschreiben.
        OutputBox.Text = settings.OutputFolder;
        AutostartSwitch.IsChecked = firstRun || App.IsAutostart;
        if (File.Exists(settings.HandBrakePath) && File.Exists(settings.FfmpegPath))
            DownloadStatus.Text = "✓ Werkzeuge sind bereits vorhanden.";
    }

    async void OnDownload(object sender, RoutedEventArgs e)
    {
        DownloadButton.IsEnabled = NextButton.IsEnabled = false;
        try
        {
            await Tools.DownloadAll(_settings, new Progress<string>(s => DownloadStatus.Text = s));
            DownloadStatus.Text = "✓ HandBrakeCLI und ffmpeg sind installiert.";
        }
        catch (Exception ex)
        {
            DownloadStatus.Text = "Fehler: " + ex.Message;
            DownloadButton.IsEnabled = true;
        }
        finally { NextButton.IsEnabled = true; }
    }

    void OnPickWatch(object sender, RoutedEventArgs e) => PickFolder(p => WatchBox.Text = p);
    void OnPickOutput(object sender, RoutedEventArgs e) => PickFolder(p => OutputBox.Text = p);

    static void PickFolder(Action<string> set)
    {
        var dlg = new OpenFolderDialog();
        if (dlg.ShowDialog() == true) set(dlg.FolderName);
    }

    void OnBack(object sender, RoutedEventArgs e) => Go(_step - 1);

    void OnNext(object sender, RoutedEventArgs e)
    {
        if (_step < 2) { Go(_step + 1); return; }

        if (Directory.Exists(WatchBox.Text) && _settings.Folders.All(f => !f.Path.Equals(WatchBox.Text, StringComparison.OrdinalIgnoreCase)))
            _settings.Folders.Add(new WatchFolder { Path = WatchBox.Text });
        _settings.OutputFolder = OutputBox.Text.Trim();
        App.SetAutostart(AutostartSwitch.IsChecked == true);
        DialogResult = true;
    }

    void Go(int step)
    {
        _step = step;
        Step1.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        Step2.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step3.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        BackButton.IsEnabled = step > 0;
        NextButton.Content = step == 2 ? "Los geht's" : "Weiter";
    }
}
