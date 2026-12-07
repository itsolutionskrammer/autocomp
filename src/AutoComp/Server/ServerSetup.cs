using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Controls;

namespace AutoComp.Server;

/// <summary>
/// Richtet den Server als Windows-Dienst ein: startet mit Windows, unter dem Konto des Benutzers (gleiche Datenbank in %AppData%,
/// gleiche Rechte auf Netzfreigaben); stürzt er ab oder beendet er sich für ein Update, startet Windows ihn neu.
/// Läuft erhöht: <c>AutoComp.exe --install-server KONTO</c>. Ersetzt die geplante Aufgabe aus 2.0–2.2.
/// </summary>
public static class ServerSetup
{
    public const string ServiceName = ServerHost.ServiceName, TaskName = "AutoComp Server", FirewallRule = "AutoComp Server";

    public static string CurrentAccount => $"{Environment.UserDomainName}\\{Environment.UserName}";

    /// <summary>Vom Assistenten aufgerufen: startet sich selbst erhöht (UAC) und wartet. true = eingerichtet.</summary>
    public static async Task<bool> InstallElevated()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--install-server \"{CurrentAccount}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
            })!;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // UAC abgelehnt
    }

    /// <summary>Im erhöhten Prozess. Exit-Code 0 = eingerichtet.</summary>
    public static int Install(string account)
    {
        string? error = null;
        string password;
        while (true)
        {
            if (AskPassword(account, error) is not { } pw) return 2;
            password = pw;
            try
            {
                Native.GrantServiceLogon(account); // vor der Prüfung: die prüft genau die Anmeldeart des Dienstes
                if (Native.CheckLogon(account, password) is { } why) { error = why; continue; }
                break;
            }
            catch (Exception ex) { return Fail("Anmelderecht für Dienste konnte nicht gesetzt werden: " + ex.Message); }
        }

        try { Native.CreateOrUpdateService(account, password, $"\"{Environment.ProcessPath}\" --server"); }
        catch (Exception ex) { return Fail("Dienst konnte nicht angelegt werden: " + ex.Message); }

        // Nur Domänen-/Privat-Netzwerke: in öffentlichen WLANs bleibt der Port zu.
        Netsh($"advfirewall firewall delete rule name=\"{FirewallRule}\"");
        if (Netsh($"advfirewall firewall add rule name=\"{FirewallRule}\" dir=in action=allow protocol=TCP localport={Protocol.DefaultPort} profile=domain,private") != 0)
            return Fail("Firewall-Regel konnte nicht angelegt werden. Andere PCs erreichen den Server erst, wenn Port " + Protocol.DefaultPort + " freigegeben ist.");

        // Alten Server (geplante Aufgabe) erst beenden, dann den Dienst starten – beide wollen denselben Port und Mutex.
        var hadTask = TaskExists();
        using var sc = new ServiceController(ServiceName);
        try
        {
            if (sc.Status != ServiceControllerStatus.Stopped) // erneute Einrichtung: neues Passwort/neuer Pfad gelten erst nach Neustart
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            StopOldServer();
            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            Thread.Sleep(5000); // beendet er sich gleich wieder (z.B. Port belegt), merken wir es hier
            sc.Refresh();
            if (sc.Status != ServiceControllerStatus.Running) throw new InvalidOperationException("Dienst hat sich nach dem Start beendet.");
        }
        catch (Exception ex)
        {
            if (hadTask)
            {
                // Alter Zustand: Dienst wieder weg, Server läuft wieder als geplante Aufgabe.
                Run("sc.exe", $"stop {ServiceName}");
                Run("sc.exe", $"delete {ServiceName}");
                RunTask();
            }
            return Fail("Dienst ließ sich nicht starten: " + ex.Message + (hadTask ? "\nDer Server läuft weiter wie bisher (geplante Aufgabe)." : ""));
        }
        if (hadTask) DeleteTask();
        return 0;
    }

    public static bool IsInstalled() => ServiceExists() || TaskExists();

    /// <summary>Server läuft noch als geplante Aufgabe (2.0–2.2) – der Client bietet die Umstellung auf den Dienst an.</summary>
    public static bool NeedsMigration() => TaskExists() && !ServiceExists();

    static bool ServiceExists() => ServiceController.GetServices().Any(s => s.ServiceName.Equals(ServiceName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Für die Deinstallation (läuft evtl. ohne Adminrechte – dann bleibt es eben stehen).</summary>
    public static void Remove()
    {
        Run("sc.exe", $"stop {ServiceName}");
        Run("sc.exe", $"delete {ServiceName}");
        DeleteTask();
    }

    // ---------- alte geplante Aufgabe ----------

    static bool TaskExists()
    {
        try { Scheduler().GetFolder("\\").GetTask(TaskName); return true; }
        catch (Exception) { return false; }
    }

    static void RunTask()
    {
        try { Scheduler().GetFolder("\\").GetTask(TaskName).Run(null); } catch (Exception) { /* dann startet sie beim nächsten Hochfahren */ }
    }

    static void DeleteTask()
    {
        try { Scheduler().GetFolder("\\").DeleteTask(TaskName, 0); } catch (Exception) { /* gibt es nicht */ }
    }

    /// <summary>Server-Prozesse aus dem Programmordner in Sitzung 0 beenden (nach einem Update läuft er nicht mehr unter der Aufgabe).</summary>
    static void StopOldServer()
    {
        try { Scheduler().GetFolder("\\").GetTask(TaskName).Stop(0); } catch (Exception) { }
        foreach (var p in Process.GetProcessesByName("AutoComp").Where(p => p.SessionId == 0)) // Clients laufen nie in Sitzung 0
            try { p.Kill(); p.WaitForExit(10_000); }
            catch (Exception) { /* schon weg */ }
        for (var i = 0; i < 20 && Mutex.TryOpenExisting(@"Global\AutoComp.Server", out var m); i++) { m.Dispose(); Thread.Sleep(500); }
    }

    static dynamic Scheduler()
    {
        dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        s.Connect();
        return s;
    }

    static void Run(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false })!;
            p.WaitForExit(15_000);
        }
        catch (Exception) { }
    }

    static int Netsh(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("netsh.exe", args) { CreateNoWindow = true, UseShellExecute = false })!;
        p.WaitForExit();
        return p.ExitCode;
    }

    static int Fail(string message)
    {
        MessageBox.Show(message, "AutoComp-Server einrichten", MessageBoxButton.OK, MessageBoxImage.Warning);
        return 1;
    }

    static string? AskPassword(string account, string? error)
    {
        var box = new Wpf.Ui.Controls.PasswordBox { Margin = new Thickness(0, 8, 0, 0) };
        var ok = new Wpf.Ui.Controls.Button { Content = "Einrichten", Appearance = Wpf.Ui.Controls.ControlAppearance.Primary, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Wpf.Ui.Controls.Button { Content = "Abbrechen", IsCancel = true };
        var win = new Wpf.Ui.Controls.FluentWindow
        {
            Title = "AutoComp-Server einrichten", Width = 460, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, ExtendsContentIntoTitleBar = true,
            Content = new StackPanel
            {
                Children =
                {
                    new Wpf.Ui.Controls.TitleBar { Title = "AutoComp-Server einrichten", ShowMaximize = false, ShowMinimize = false },
                    new StackPanel
                    {
                        Margin = new Thickness(20, 8, 20, 20),
                        Children =
                        {
                            new TextBlock
                            {
                                TextWrapping = TextWrapping.Wrap,
                                Text = $"Der Server läuft als Windows-Dienst unter dem Konto {account} – auch wenn niemand angemeldet ist, und Windows startet ihn nach einem Absturz neu. " +
                                       "Windows braucht dafür das Passwort dieses Kontos (Windows speichert es, nicht AutoComp).",
                            },
                            new TextBlock { Text = error ?? "", Foreground = System.Windows.Media.Brushes.IndianRed, Margin = new Thickness(0, 8, 0, 0),
                                            Visibility = error is null ? Visibility.Collapsed : Visibility.Visible },
                            box,
                            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { ok, cancel } },
                        },
                    },
                },
            },
        };
        ok.Click += (_, _) => win.DialogResult = true;
        win.Loaded += (_, _) => box.Focus();
        return win.ShowDialog() == true ? box.Password : null;
    }
}
