using System.IO;
using Microsoft.AspNetCore.SignalR;

namespace AutoComp.Server;

/// <summary>Alle Befehle der Clients. Jeder Aufruf läuft durch <see cref="AuthFilter"/> (angemeldet, Benutzer im Protokoll).</summary>
public class AutoCompHub(ServerState s) : Hub
{
    UserInfo Me => (UserInfo)Context.Items["user"]!;

    void RequireAdmin()
    {
        if (Me.Role != Roles.Admin) throw new HubException("Nur für Administratoren.");
    }

    public StateDto GetState() =>
        new(s.Info, Me, s.Queue.Jobs.Select(JobDto.From).ToList(), s.Queue.Paused, s.SettingsJson(), Db.Dir);

    public void Logout()
    {
        if (Context.GetHttpContext()?.Items["token"] is string token) Users.Logout(token);
        Log.Info(Log.Users, $"Abgemeldet: {Me.Name}");
    }

    // ---------- Warteschlange ----------

    /// <summary>Server-Pfade (Dateien oder Ordner). Kehrt sofort zurück – große Ordner werden im Hintergrund eingereiht.</summary>
    public void Add(string[] paths) => _ = Task.Run(() => { foreach (var p in paths) s.Queue.Add(Mounts.ToLocal(p)); });

    public void Cancel(Guid id)
    {
        if (s.Queue.Find(id) is { } job) s.Queue.Cancel(job);
    }

    public void SetPaused(bool paused) => s.Queue.Paused = paused;
    public void Scan() => _ = s.Queue.ScanFolders();
    public void ClearFinished() => s.Queue.ClearFinished();

    // ---------- Einstellungen ----------

    /// <returns>Neue Revision.</returns>
    public int SaveSettings(string json) => s.SaveSettings(json, Me);

    /// <summary>Was die Grafikkarte des Servers kodieren kann (erster Aufruf startet die Erkennung, dauert einige Sekunden).</summary>
    public async Task<string> GpuInfo() => Gpu.Describe(await Gpu.Detect(s.Settings.FfmpegPath));

    public List<string> PresetNames(Guid profileId) => HandBrakePreset.ReadFor(Profile(profileId)).Select(p => p.Name).ToList();

    /// <summary>Preset-Datei vom Client-PC: Inhalt kommt mit, der Server legt seine eigene Kopie an.</summary>
    public void ImportPreset(Guid profileId, string fileName, string content)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "autocomp-import-" + Guid.NewGuid());
        Directory.CreateDirectory(tmp);
        try
        {
            var file = Path.Combine(tmp, Path.GetFileName(fileName)); // nur der Name – kein Pfad vom Client
            File.WriteAllText(file, content);
            lock (s.Settings.Sync)
            {
                HandBrakePreset.Import(Profile(profileId), file);
                s.Commit(Me.Name);
            }
        }
        finally { Directory.Delete(tmp, true); }
    }

    Profile Profile(Guid id)
    {
        lock (s.Settings.Sync)
            return s.Settings.Profiles.FirstOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("Profil nicht gefunden – erst speichern.");
    }

    public Task DownloadTools()
    {
        RequireAdmin();
        return s.DownloadTools();
    }

    // ---------- Protokoll, Statistik ----------

    public List<LogEntry> GetLog(DateTime since) => Log.Query(since, 20_000);

    public StatsDto GetStats(DateTime since) =>
        new(Stats.Totals(since), Stats.ByProfile(since), Stats.ByMonth(since), Stats.Recent(since));

    /// <summary>Verlauf der letzten Stunde + freier Platz der überwachten Ordner und des Ausgabeordners.</summary>
    public MetricsDto GetMetrics()
    {
        List<string> paths;
        lock (s.Settings.Sync)
            paths = [.. s.Settings.Folders.Select(f => f.Path), .. new[] { s.Settings.OutputFolder }.Where(p => p.Length > 0)];
        return s.Monitor.Snapshot(paths);
    }

    // ---------- Dateiauswahl auf dem Server ----------

    /// <summary>Leer = Laufwerke (Linux: /). Netzlaufwerke der Windows-Sitzung gibt es im Server nicht – dafür UNC-Pfade (\\server\freigabe).</summary>
    public List<DirEntry> ListDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) && !OperatingSystem.IsWindows()) path = "/";
        if (string.IsNullOrWhiteSpace(path))
            return DriveInfo.GetDrives().Where(d => d.IsReady)
                .Select(d => new DirEntry($"{d.Name.TrimEnd('\\')} {d.VolumeLabel}".Trim(), d.Name, true, -1)).ToList();

        var dir = new DirectoryInfo(path);
        if (!dir.Exists) throw new DirectoryNotFoundException($"Ordner nicht gefunden: {path}");
        var visible = new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.System, IgnoreInaccessible = true };
        return dir.EnumerateDirectories("*", visible).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(d => new DirEntry(d.Name, d.FullName, true, -1))
            .Concat(dir.EnumerateFiles("*", visible).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(f => new DirEntry(f.Name, f.FullName, false, f.Length)))
            .ToList();
    }

    // ---------- Benutzer (Administrator) ----------

    public List<UserInfo> GetUsers()
    {
        RequireAdmin();
        return Users.List();
    }

    public void CreateUser(string name, string password, string role)
    {
        RequireAdmin();
        Users.Create(name, password, role);
    }

    /// <param name="password">null = unverändert.</param>
    public void UpdateUser(long id, string? password, string role)
    {
        RequireAdmin();
        Users.Update(id, password, role);
    }

    public void DeleteUser(long id)
    {
        RequireAdmin();
        if (id == Me.Id) throw new HubException("Du kannst dich nicht selbst löschen.");
        Users.Delete(id);
    }

    // ---------- Active Directory (Administrator) ----------

    public DirectoryConfig GetDirectory()
    {
        RequireAdmin();
        return ActiveDirectory.ForClient();
    }

    /// <summary>Passwort leer = gespeichertes verwenden. Unbestätigtes Zertifikat → Fingerprint im Ergebnis, der Client fragt nach.</summary>
    public Task<DirectoryTest> TestDirectory(DirectoryConfig config)
    {
        RequireAdmin();
        return ActiveDirectory.Test(config);
    }

    public Task<DirectoryConfig> SaveDirectory(DirectoryConfig config)
    {
        RequireAdmin();
        return ActiveDirectory.Save(config);
    }

    // ---------- Server-Update (Administrator) ----------

    /// <returns>Verfügbare Version oder null.</returns>
    public async Task<string?> CheckServerUpdate()
    {
        RequireAdmin();
        return await s.CheckUpdate();
    }

    public async Task UpdateServer()
    {
        RequireAdmin();
        if (await s.CheckUpdate() is null) throw new HubException("Der Server ist aktuell.");
        _ = Task.Run(async () => // Antwort geht noch raus, dann beendet sich der Server
        {
            try { await s.ApplyUpdate(); }
            catch (Exception ex) { Log.Error(Log.Update, "Server-Update fehlgeschlagen: " + ex.Message); }
        });
    }
}
