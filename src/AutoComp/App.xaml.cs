using System.Diagnostics;
using System.Windows;
using AutoComp.Client;
using AutoComp.Server;
using Velopack;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace AutoComp;

/// <summary>Ein Programm, drei Rollen: Client (Oberfläche), <c>--server</c> (ohne Fenster), <c>--install-server</c> (erhöht, einmalig).</summary>
public static class Program
{
    [STAThread]
    public static int Main()
    {
        VelopackApp.Build() // muss zuerst laufen (Install-/Update-Hooks)
            .OnBeforeUninstallFastCallback(_ => RemoveServerTask())
            .Run();
        var args = Environment.GetCommandLineArgs();

        if (args.Contains("--server")) return ServerHost.Run();

        if (Array.IndexOf(args, "--install-server") is var i and >= 0 && i + 1 < args.Length)
        {
            // Über App.Run: WPF löst OnStartup sonst in der ersten Nachrichtenschleife (Passwort-Dialog) aus und öffnet den Client.
            var setup = new App { InstallAccount = args[i + 1] };
            setup.InitializeComponent();
            return setup.Run();
        }

        // Autostart aus Version 1.x („--tray“): die Arbeit macht jetzt der Server – Eintrag entfernen, nichts öffnen.
        if (args.Contains("--tray"))
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            key?.DeleteValue("AutoComp", false);
            return 0;
        }

        // Ein Client pro Windows-Sitzung; ein zweiter Start holt das vorhandene Fenster nach vorn.
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "AutoComp.ShowWindow");
        using var mutex = new Mutex(false, "AutoComp.SingleInstance");
        bool first;
        try { first = mutex.WaitOne(args.Contains("--restart") ? 15_000 : 0); } // Neustart: warten, bis die alte Instanz zu ist
        catch (AbandonedMutexException) { first = true; }
        if (!first)
        {
            showSignal.Set();
            return 0;
        }

        var app = new App();
        app.InitializeComponent();
        ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => app.Dispatcher.BeginInvoke(() =>
            app.Windows.OfType<MainWindow>().FirstOrDefault()?.BringToFront()), null, Timeout.Infinite, executeOnlyOnce: false);
        return app.Run();
    }

    static void RemoveServerTask()
    {
        // ponytail: ohne Adminrechte klappt das evtl. nicht; Firewall-Regel bleibt stehen (harmlos, Port ist dann zu).
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", $"/delete /tn \"{ServerSetup.TaskName}\" /f") { CreateNoWindow = true, UseShellExecute = false });
            p?.WaitForExit(10_000);
        }
        catch (Exception) { /* Deinstallation nicht blockieren */ }
    }
}

public partial class App : Application
{
    /// <summary>Gesetzt bei <c>--install-server</c>: nur die Einrichtung, kein Client.</summary>
    public string? InstallAccount { get; init; }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (InstallAccount is not null)
        {
            ApplyTheme(AppTheme.System);
            Shutdown(ServerSetup.Install(InstallAccount));
            return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            System.Windows.MessageBox.Show(ex.Exception.ToString(), "AutoComp – unerwarteter Fehler");
            ex.Handled = true;
            if (MainWindow is null) Shutdown(1); // ohne Hauptfenster wäre der Prozess unsichtbar und hängend
        };

        var config = ClientConfig.Load();
        ApplyTheme(config.Theme);
        if (config.Token is null && new ConnectWindow(config, relogin: config.Address.Length > 0).ShowDialog() != true)
        {
            Shutdown();
            return;
        }

        var window = new MainWindow(new ServerConnection(config));
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose; // kein Tray mehr: der Server arbeitet ohne Client weiter
        window.Show();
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
