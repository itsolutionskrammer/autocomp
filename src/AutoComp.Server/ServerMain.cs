using System.Text;

namespace AutoComp.Server;

/// <summary>Eigenständiger Server (Linux/Debian-Paket). Unter Windows startet AutoComp.exe --server denselben <see cref="ServerHost"/>.</summary>
static class ServerMain
{
    static int Main(string[] args)
    {
        if (args is ["--add-admin", var name]) return AddAdmin(name);
        return ServerHost.Run();
    }

    /// <summary>Ersten (oder weiteren) Administrator anlegen: <c>sudo autocomp-admin NAME</c>.</summary>
    static int AddAdmin(string name)
    {
        var pw = ReadPassword("Passwort: ");
        if (ReadPassword("Wiederholen: ") != pw) { Console.Error.WriteLine("Die Passwörter stimmen nicht überein."); return 1; }
        Db.Open();
        try
        {
            Users.Create(name, pw, Roles.Admin);
            Console.WriteLine($"Administrator „{name.Trim()}“ angelegt. Im AutoComp-Client mit diesem Server verbinden und anmelden.");
            return 0;
        }
        catch (InvalidOperationException ex) { Console.Error.WriteLine(ex.Message); return 1; }
        finally { Db.Close(); }
    }

    static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var sb = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var k && k.Key != ConsoleKey.Enter)
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; }
            else if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        Console.WriteLine();
        return sb.ToString();
    }
}
