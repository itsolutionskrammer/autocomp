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
        // Ein zweiter Start (Startmenü, Desktop) holt stattdessen das Fenster der laufenden Instanz hervor.
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "AutoComp.ShowWindow");
        using var mutex = new Mutex(true, "AutoComp.SingleInstance", out bool first);
        if (!first)
        {
            if (!Environment.GetCommandLineArgs().Contains("--tray")) showSignal.Set(); // Autostart soll nichts aufpoppen lassen
            return;
        }

        var app = new App();
        app.InitializeComponent();
        ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => app.Dispatcher.BeginInvoke(() =>
            app.Windows.OfType<MainWindow>().FirstOrDefault()?.ShowFromTray()), null, Timeout.Infinite, executeOnlyOnce: false);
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
            Log.Error(Log.App, "Unerwarteter Fehler: " + ex.Exception);
            System.Windows.MessageBox.Show(ex.Exception.ToString(), "AutoComp – unerwarteter Fehler");
            ex.Handled = true;
            if (!_started) Shutdown(1); // ohne Hauptfenster wäre der Prozess unsichtbar und hängend
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log.Error(Log.App, "Absturz: " + ex.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, ex) => Log.Error(Log.App, "Unbeobachteter Fehler: " + ex.Exception);

        Db.Open(); // schlägt fehl (z.B. Datei beschädigt) → Fehlermeldung und Ende, nie überschreiben
        Log.Init();
        Log.Info(Log.App, $"AutoComp {typeof(App).Assembly.GetName().Version?.ToString(3)} gestartet" + (e.Args.Contains("--tray") ? " (im Tray)" : ""));

        var settings = Settings.Load(out bool firstRun);
        ApplyTheme(settings.Theme);

        // Auch bei fehlenden Werkzeugen (z.B. nach Neuinstallation – Velopack leert %LocalAppData%\AutoComp).
        var toolsMissing = !File.Exists(settings.HandBrakePath) || !File.Exists(settings.FfmpegPath);
        if (firstRun || toolsMissing)
        {
            Log.Info(Log.App, firstRun ? "Erster Start – Einrichtungsassistent geöffnet" : "Werkzeuge fehlen – Einrichtungsassistent geöffnet");
            var ok = new SetupWizard(settings, firstRun).ShowDialog() == true;
            Log.Info(Log.App, ok ? "Einrichtungsassistent abgeschlossen" : "Einrichtungsassistent abgebrochen");
            if (!ok && firstRun)
            {
                Shutdown();
                return;
            }
        }
        settings.Save();
        // Bei jedem Ende speichern – auch Tray-Beenden, Abmelden, Herunterfahren, Update-Neustart.
        Exit += (_, _) => { settings.Save(); Log.Info(Log.App, "AutoComp beendet"); Db.Close(); };
        SessionEnding += (_, ex) => { settings.Save(); Log.Info(Log.App, $"Windows-Sitzung endet ({ex.ReasonSessionEnding})"); };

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
        Log.Info(Log.Settings, on ? $"Autostart aktiviert ({Environment.ProcessPath})" : "Autostart deaktiviert");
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
