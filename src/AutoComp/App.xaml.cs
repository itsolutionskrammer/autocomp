using System.IO;
using System.Windows;
using Velopack;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace AutoComp;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        VelopackApp.Build().Run(); // muss zuerst laufen (Install-/Update-Hooks)

        // Nur eine Instanz: zwei Instanzen würden dieselben Dateien parallel komprimieren.
        using var mutex = new Mutex(true, "AutoComp.SingleInstance", out bool first);
        if (!first) return;

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}

public partial class App : Application
{
    bool _started;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, ex) =>
        {
            System.Windows.MessageBox.Show(ex.Exception.ToString(), "AutoComp – unerwarteter Fehler");
            ex.Handled = true;
            if (!_started) Shutdown(1); // ohne Hauptfenster wäre der Prozess unsichtbar und hängend
        };

        var settings = Settings.Load(out bool firstRun);
        ApplyTheme(settings.Theme);

        // Auch bei fehlenden Werkzeugen (z.B. nach Neuinstallation – Velopack leert %LocalAppData%\AutoComp).
        var toolsMissing = !File.Exists(settings.HandBrakePath) || !File.Exists(settings.FfmpegPath);
        if ((firstRun || toolsMissing) && new SetupWizard(settings, firstRun).ShowDialog() != true && firstRun)
        {
            Shutdown();
            return;
        }
        settings.Save();

        var window = new MainWindow(settings);
        _started = true;
        if (!e.Args.Contains("--tray")) window.Show();
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsAutostart => Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("AutoComp") is not null;

    public static void SetAutostart(bool on)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue("AutoComp", $"\"{Environment.ProcessPath}\" --tray");
        else key.DeleteValue("AutoComp", false);
    }

    public static void ApplyTheme(AppTheme theme)
    {
        if (theme == AppTheme.System)
            ApplicationThemeManager.ApplySystemTheme(true);
        else
            ApplicationThemeManager.Apply(theme == AppTheme.Hell ? ApplicationTheme.Light : ApplicationTheme.Dark,
                WindowBackdropType.Mica, true);
    }
}
