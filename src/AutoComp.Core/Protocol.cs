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
    public const string RepoUrl = "https://github.com/itsolutionskrammer/autocomp";

    /// <summary>Server → Client.</summary>
    public const string JobChanged = nameof(JobChanged), JobRemoved = nameof(JobRemoved), PausedChanged = nameof(PausedChanged),
        LogWritten = nameof(LogWritten), SettingsChanged = nameof(SettingsChanged), StatsChanged = nameof(StatsChanged),
        ToolsProgress = nameof(ToolsProgress), ServerUpdating = nameof(ServerUpdating);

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
