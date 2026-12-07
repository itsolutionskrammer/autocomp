namespace AutoComp;

/// <summary>
/// Pfade auf dem Server – Windows (C:\…, \\server\freigabe\…) oder Linux (/mnt/…), unabhängig vom System des Clients.
/// Path.GetDirectoryName/GetFileName taugen dafür nicht: sie trennen nur am Trennzeichen des Client-Systems.
/// </summary>
public static class ServerPath
{
    public static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    /// <summary>Übergeordneter Ordner; "" = Laufwerksliste bzw. Wurzel.</summary>
    public static string Parent(string path)
    {
        if (path.StartsWith('/'))
        {
            var t = path.TrimEnd('/');
            var i = t.LastIndexOf('/');
            return i > 0 ? t[..i] : t.Length > 0 ? "/" : "";
        }
        var p = path.TrimEnd('\\');
        var j = p.LastIndexOf('\\');
        var parent = j < 0 || p.StartsWith(@"\\") && p.Count(c => c == '\\') <= 3 ? "" : p[..j]; // Laufwerk/Freigabe → Laufwerksliste
        return parent.Length == 2 && parent[1] == ':' ? parent + "\\" : parent;
    }

    /// <summary>Programmdatei <paramref name="name"/> – unter Windows mit .exe, unter Linux ohne.</summary>
    public static bool IsProgram(string fileName, string name) =>
        fileName.Equals(name, StringComparison.OrdinalIgnoreCase) || fileName.Equals(name + ".exe", StringComparison.OrdinalIgnoreCase);

    public const string BrowserHint = @"Windows-Server: Laufwerke, Netzlaufwerke als UNC-Pfad (\\server\freigabe) · Linux-Server: Freigaben unter /mnt.";
}
