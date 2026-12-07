using System.Text.RegularExpressions;

namespace AutoComp.Server;

/// <summary>
/// Linux-Server: Windows-Clients schicken beim Drag &amp; Drop UNC-Pfade (\\nas\videos\a.mkv). Ist die Freigabe hier per CIFS
/// eingebunden (/mnt/videos), wird daraus /mnt/videos/a.mkv. Unter Windows und ohne passende Einbindung bleibt der Pfad unverändert.
/// </summary>
static partial class Mounts
{
    public static string ToLocal(string path)
    {
        if (OperatingSystem.IsWindows() || !path.StartsWith(@"\\")) return path;
        try { return Translate(path, File.ReadAllText("/proc/mounts")) ?? path; }
        catch (IOException) { return path; }
    }

    /// <summary>Lokaler Pfad oder null. <paramref name="mounts"/> im Format von /proc/mounts.</summary>
    public static string? Translate(string unc, string mounts)
    {
        var p = unc.Replace('\\', '/');
        foreach (var line in mounts.Split('\n'))
        {
            var f = line.Split(' ');
            if (f.Length < 3 || f[2] is not ("cifs" or "smb3")) continue;
            var (source, target) = (Unescape(f[0]).TrimEnd('/'), Unescape(f[1]).TrimEnd('/'));
            if (p.Equals(source, StringComparison.OrdinalIgnoreCase)) return target.Length == 0 ? "/" : target;
            if (p.StartsWith(source + "/", StringComparison.OrdinalIgnoreCase)) return target + p[source.Length..];
        }
        return null;
    }

    // /proc/mounts schreibt Leerzeichen & Co. oktal (\040).
    static string Unescape(string s) => Octal().Replace(s, m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex Octal();
}
