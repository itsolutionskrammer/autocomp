using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace AutoComp;

/// <summary>Lädt HandBrakeCLI und ffmpeg/ffprobe von den offiziellen GitHub-Releases.</summary>
public static class Tools
{
    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoComp", "tools");

    const string FfmpegZip = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";
    const string HandBrakeApi = "https://api.github.com/repos/HandBrake/HandBrake/releases/latest";

    static readonly HttpClient Http = new() { DefaultRequestHeaders = { { "User-Agent", "AutoComp" } } };

    public static string? Find(string exe) =>
        Directory.Exists(Dir) ? Directory.EnumerateFiles(Dir, exe, SearchOption.AllDirectories).FirstOrDefault() : null;

    /// <summary>Lädt beide Tools herunter und trägt die Pfade in die Einstellungen ein.</summary>
    public static async Task DownloadAll(Settings s, IProgress<string> status)
    {
        Log.Info(Log.Tools, "Download von HandBrakeCLI und ffmpeg gestartet");
        try { await DownloadAllCore(s, status); }
        catch (Exception ex)
        {
            Log.Error(Log.Tools, "Download fehlgeschlagen: " + ex.Message);
            throw;
        }
        Log.Info(Log.Tools, $"Werkzeuge installiert: {s.HandBrakePath}, {s.FfmpegPath}");
    }

    static async Task DownloadAllCore(Settings s, IProgress<string> status)
    {
        status.Report("Suche aktuelle HandBrakeCLI-Version …");
        using (var doc = JsonDocument.Parse(await Http.GetStringAsync(HandBrakeApi)))
        {
            var url = doc.RootElement.GetProperty("assets").EnumerateArray()
                .Select(a => a.GetProperty("browser_download_url").GetString()!)
                .FirstOrDefault(u => u.Contains("HandBrakeCLI") && u.EndsWith("win-x86_64.zip"))
                ?? throw new InvalidOperationException("HandBrakeCLI-Download für Windows nicht gefunden.");
            await DownloadZip(url, "handbrake", "HandBrakeCLI", status);
        }
        await DownloadZip(FfmpegZip, "ffmpeg", "ffmpeg", status);

        s.HandBrakePath = Find("HandBrakeCLI.exe") ?? throw new FileNotFoundException("HandBrakeCLI.exe fehlt im Archiv.");
        s.FfmpegPath = Find("ffmpeg.exe") ?? throw new FileNotFoundException("ffmpeg.exe fehlt im Archiv.");
        status.Report("Tools installiert.");
    }

    static async Task DownloadZip(string url, string folder, string label, IProgress<string> status)
    {
        Log.Detail(Log.Tools, $"Lade {label} von {url}");
        var zip = Path.Combine(Path.GetTempPath(), $"autocomp-{folder}.zip");
        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync();
            await using var dst = File.Create(zip);
            var buf = new byte[1 << 16];
            long done = 0;
            int n, lastPct = -1;
            while ((n = await src.ReadAsync(buf)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n));
                done += n;
                var pct = total > 0 ? (int)(done * 100 / total) : 0;
                if (pct != lastPct) status.Report($"Lade {label} … {pct} %");
                lastPct = pct;
            }
        }
        status.Report($"Entpacke {label} …");
        var target = Path.Combine(Dir, folder);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        ZipFile.ExtractToDirectory(zip, target);
        File.Delete(zip);
    }
}
