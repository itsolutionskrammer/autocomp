using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AutoComp;

/// <summary>Was zwischen Server und Client über SignalR läuft. Bei inkompatiblen Änderungen <see cref="Version"/> erhöhen.</summary>
public static class Protocol
{
    public const int Version = 1;
    public const int DefaultPort = 8765;
    public const string HubPath = "/hub";
    /// <summary>Updates (Velopack, GitHub Releases) für Server, Windows- und Mac-App.</summary>
    public const string RepoUrl = "https://github.com/lukask175/autocomp";

    /// <summary>Server → Client.</summary>
    public const string JobChanged = nameof(JobChanged), JobRemoved = nameof(JobRemoved), PausedChanged = nameof(PausedChanged),
        LogWritten = nameof(LogWritten), SettingsChanged = nameof(SettingsChanged), StatsChanged = nameof(StatsChanged),
        ToolsProgress = nameof(ToolsProgress), ServerUpdating = nameof(ServerUpdating);

    /// <summary>Frage beim ersten LDAPS-Test (Windows- und Mac-App gleich).</summary>
    public static string DirectoryCertificateQuestion(string seen, string known) =>
        (known.Length == 0 ? "Der Domänencontroller meldet dieses Zertifikat:" : "ACHTUNG: Das Zertifikat des Domänencontrollers hat sich geändert. Neu:")
        + $"\n\n{seen}\n\nVergleichen auf dem Domänencontroller (PowerShell):\n"
        + "Get-ChildItem Cert:\\LocalMachine\\My | ForEach-Object { $_.GetCertHashString('SHA256') }\n"
        + "(dort ohne Doppelpunkte)\n\nStimmt es überein? Dann vertraut AutoComp ab jetzt genau diesem Zertifikat.";

    /// <summary>SHA-256 des Zertifikats als „AB:CD:…“ – das, was Clients beim ersten Verbinden bestätigen und danach prüfen.</summary>
    public static string Fingerprint(X509Certificate cert) =>
        string.Join(":", Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())).Chunk(2).Select(c => new string(c)));
}

/// <summary>Ohne Anmeldung abrufbar (/api/info) – nichts Vertrauliches.</summary>
public record ServerInfo(string Machine, string Version, int Protocol);

public record LoginRequest(string Name, string Password);
public record LoginResponse(string? Token, string? Error);

public record JobDto(Guid Id, string Input, JobState State, string Status, double Progress, string Detail, string? User)
{
    public static JobDto From(Job j) => new(j.Id, j.Input, j.State, j.Status, j.Progress, j.Detail, j.User);
}

/// <param name="Settings">JSON (<see cref="AutoComp.Settings.ToJson"/>) – enthält die Revision für die optimistische Sperre.</param>
public record StateDto(ServerInfo Server, Server.UserInfo Me, List<JobDto> Jobs, bool Paused, string Settings, string DataPath);

public record StatsDto(StatTotals Totals, List<StatRow> ByProfile, List<StatRow> ByMonth, List<JobRow> Recent);

/// <param name="Size">-1 bei Ordnern und Laufwerken.</param>
public record DirEntry(string Name, string Path, bool IsDir, long Size);

/// <summary>Ein Messpunkt der Server-Auslastung.</summary>
/// <param name="Cpu">Prozent aller Kerne.</param>
/// <param name="Memory">Belegter Arbeitsspeicher in Prozent.</param>
/// <param name="NetIn">Byte/s über alle Netzwerkkarten.</param>
/// <param name="Temp">°C, null wenn der Rechner keine Temperatur meldet.</param>
public record MetricSample(DateTime Time, double Cpu, double Memory, double NetIn, double NetOut, double? Temp);

public record DiskInfo(string Path, long Total, long Free)
{
    [System.Text.Json.Serialization.JsonIgnore] public double UsedPercent => Total > 0 ? 100.0 * (Total - Free) / Total : 0;
    [System.Text.Json.Serialization.JsonIgnore] public string Text => $"{Chart.Gb(Free)} frei von {Chart.Gb(Total)}";
}

/// <param name="Samples">Älteste zuerst, höchstens <see cref="Keep"/>.</param>
/// <param name="Note">Statt Werten: warum es keine gibt (z.B. Windows-Server).</param>
public record MetricsDto(List<MetricSample> Samples, long MemoryTotal, int Cores, List<DiskInfo> Disks, string? Note)
{
    public const int IntervalSeconds = 5, Keep = 720; // eine Stunde
}

/// <summary>Kurve für die Auslastungs-Seite: neuester Wert am rechten Rand, eine Stunde über die ganze Breite.</summary>
public static class Chart
{
    /// <returns>Punkte in Pixeln (0,0 = oben links); Werte über <paramref name="max"/> werden oben abgeschnitten.</returns>
    public static List<(double X, double Y)> Points(IReadOnlyList<double> values, double max, double width, double height)
    {
        var step = width / (MetricsDto.Keep - 1);
        return values.Select((v, i) => (width - (values.Count - 1 - i) * step, height - Math.Clamp(v / max, 0, 1) * height)).ToList();
    }

    /// <summary>Obergrenze für das Netzwerk-Diagramm: aufgerundet, mindestens 1 MB/s.</summary>
    public static double NetMax(IEnumerable<double> values) => Math.Max(1 << 20, values.DefaultIfEmpty(0).Max() * 1.2);

    public static string Gb(double bytes) => bytes >= 1L << 40 ? $"{bytes / (1L << 40):0.0} TB" : $"{bytes / (1 << 30):0.0} GB";

    public static string Rate(double bytesPerSecond) =>
        bytesPerSecond >= 1 << 20 ? $"{bytesPerSecond / (1 << 20):0.0} MB/s" : $"{bytesPerSecond / 1024:0} KB/s";
}
