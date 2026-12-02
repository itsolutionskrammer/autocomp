using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Controls;

namespace AutoComp.Server;

/// <summary>
/// Richtet den Server als geplante Aufgabe ein: beim Systemstart, unabhängig von der Anmeldung, unter dem Konto des Benutzers
/// (gleiche Datenbank in %AppData%, gleiche Rechte auf Netzfreigaben). Läuft erhöht: <c>AutoComp.exe --install-server KONTO</c>.
/// </summary>
public static class ServerSetup
{
    public const string TaskName = "AutoComp Server", FirewallRule = "AutoComp Server";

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
        while (true)
        {
            var password = AskPassword(account, error);
            if (password is null) return 2;
            try
            {
                RegisterTask(account, password);
                break;
            }
            catch (COMException ex) when ((uint)ex.HResult == 0x8007052E) { error = "Anmeldung fehlgeschlagen – Passwort falsch?"; }
            catch (COMException ex) when ((uint)ex.HResult == 0x80070569)
            {
                return Fail($"Das Konto {account} darf keine Hintergrundaufgaben ausführen (Recht „Als Stapelverarbeitungsauftrag anmelden“ fehlt).");
            }
            catch (Exception ex) { return Fail("Geplante Aufgabe konnte nicht angelegt werden: " + ex.Message); }
        }

        // Nur Domänen-/Privat-Netzwerke: in öffentlichen WLANs bleibt der Port zu.
        Netsh($"advfirewall firewall delete rule name=\"{FirewallRule}\"");
        if (Netsh($"advfirewall firewall add rule name=\"{FirewallRule}\" dir=in action=allow protocol=TCP localport={Protocol.DefaultPort} profile=domain,private") != 0)
            return Fail("Firewall-Regel konnte nicht angelegt werden. Andere PCs erreichen den Server erst, wenn Port " + Protocol.DefaultPort + " freigegeben ist.");

        try { Scheduler().GetFolder("\\").GetTask(TaskName).Run(null); }
        catch (Exception ex) { return Fail("Aufgabe angelegt, aber nicht gestartet: " + ex.Message); }
        return 0;
    }

    public static bool IsInstalled()
    {
        try { Scheduler().GetFolder("\\").GetTask(TaskName); return true; }
        catch (Exception) { return false; }
    }

    static dynamic Scheduler()
    {
        dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        s.Connect();
        return s;
    }

    static void RegisterTask(string account, string password)
    {
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>AutoComp-Server: komprimiert Videos im Hintergrund, gesteuert über die AutoComp-Clients.</Description></RegistrationInfo>
              <Triggers>
                <!-- Wiederholung als Wächter: läuft der Server schon, beendet sich der neue Prozess sofort (Mutex). -->
                <BootTrigger><Enabled>true</Enabled><Repetition><Interval>PT5M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition></BootTrigger>
              </Triggers>
              <Principals><Principal id="Author"><UserId>{SecurityElement.Escape(account)}</UserId><LogonType>Password</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(Environment.ProcessPath)}</Command><Arguments>--server</Arguments></Exec></Actions>
            </Task>
            """;
        // 6 = CREATE_OR_UPDATE, 1 = TASK_LOGON_PASSWORD. Windows speichert das Passwort, AutoComp nicht.
        Scheduler().GetFolder("\\").RegisterTask(TaskName, xml, 6, account, password, 1, null);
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
                                Text = $"Der Server läuft als geplante Aufgabe unter dem Windows-Konto {account} – auch wenn niemand angemeldet ist. " +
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
