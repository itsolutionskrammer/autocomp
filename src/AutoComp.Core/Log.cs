using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace AutoComp;

public enum LogLevel { Detail, Info, Warnung, Fehler }

/// <param name="User">AutoComp-Benutzer, der die Aktion ausgelöst hat; null = Server selbst (Überwachung, Encoder …).</param>
public record LogEntry(DateTime Time, LogLevel Level, string Area, string Message, string? File = null, string? User = null)
{
    [JsonIgnore] public string FirstLine => Message.Split('\n')[0];
    [JsonIgnore] public string? FileName => File is null ? null : Path.GetFileName(File);
}

/// <summary>Protokolliert alle Aktionen in die Datenbank (Tabelle log) und meldet sie über <see cref="Written"/> weiter.</summary>
public static class Log
{
    public const string App = "App", Queue = "Warteschlange", Watcher = "Überwachung", Encoder = "Encoder",
        Settings = "Einstellungen", Tools = "Werkzeuge", Update = "Update", Users = "Benutzer";
    public static readonly string[] Areas = [App, Queue, Watcher, Encoder, Settings, Tools, Update, Users];

    /// <summary>Tagesdateien bis Version 1.0.5 – werden beim ersten Start einmalig in die Datenbank übernommen.</summary>
    public static string LegacyDir { get; set; } = Path.Combine( // setzbar nur für Tests
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoComp", "logs");

    public const int RetentionDays = 30;

    /// <summary>Wer die aktuelle Aktion ausgelöst hat – fließt mit async-Aufrufen mit (Hub-Aufruf → Warteschlange → Log).</summary>
    public static readonly AsyncLocal<string?> CurrentUser = new();

    /// <summary>Nach jedem geschriebenen Eintrag (beliebiger Thread).</summary>
    public static event Action<LogEntry>? Written;

    static bool _enabled;

    /// <summary>Einmal beim Start, nach <see cref="Db.Open"/>. Ohne Init (z.B. in Tests) ist Logging ein No-op.</summary>
    public static void Init()
    {
        var imported = ImportLegacyFiles();
        Db.Use(c => Db.Cmd(c, "DELETE FROM log WHERE time < $t", ("$t", Db.Time(DateTime.Now.AddDays(-RetentionDays)))).ExecuteNonQuery());
        _enabled = true;
        if (imported is { } n) Info(App, $"{n.Entries} Protokolleinträge aus {n.Files} Log-Dateien in die Datenbank übernommen");
    }

    /// <summary>Neueste zuerst.</summary>
    public static List<LogEntry> Query(DateTime since, int max) => Db.Use(c =>
    {
        using var r = Db.Cmd(c, "SELECT time, level, area, message, file, user FROM log WHERE time >= $s ORDER BY time DESC, id DESC LIMIT $n",
            ("$s", Db.Time(since)), ("$n", max)).ExecuteReader();
        var list = new List<LogEntry>();
        while (r.Read())
            list.Add(new(Db.ParseTime(r.GetString(0)), (LogLevel)r.GetInt32(1), r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        return list;
    });

    static (int Files, int Entries)? ImportLegacyFiles()
    {
        if (!Directory.Exists(LegacyDir)) return null;
        var files = Directory.GetFiles(LegacyDir, "autocomp-*.log").Order().ToList();
        var json = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var count = 0;
        Db.Use(c => Db.Transaction(c, () =>
        {
            foreach (var f in files)
                foreach (var line in File.ReadLines(f))
                    try { if (JsonSerializer.Deserialize<LogEntry>(line, json) is { } e) { Insert(c, e); count++; } }
                    catch (JsonException) { /* abgeschnittene Zeile, z.B. nach Absturz */ }
        }));
        // Erst nach erfolgreichem Commit löschen – vorher bleiben die Dateien die einzige Kopie.
        foreach (var f in files) File.Delete(f);
        try { Directory.Delete(LegacyDir); } catch (IOException) { /* fremde Dateien im Ordner: liegen lassen */ }
        return files.Count > 0 ? (files.Count, count) : null;
    }

    static void Insert(SqliteConnection c, LogEntry e) =>
        Db.Cmd(c, "INSERT INTO log (time, level, area, message, file, user) VALUES ($t, $l, $a, $m, $f, $u)",
            ("$t", Db.Time(e.Time)), ("$l", (int)e.Level), ("$a", e.Area), ("$m", e.Message), ("$f", e.File), ("$u", e.User)).ExecuteNonQuery();

    public static void Detail(string area, string message, string? file = null) => Write(LogLevel.Detail, area, message, file);
    public static void Info(string area, string message, string? file = null) => Write(LogLevel.Info, area, message, file);
    public static void Warn(string area, string message, string? file = null) => Write(LogLevel.Warnung, area, message, file);
    public static void Error(string area, string message, string? file = null) => Write(LogLevel.Fehler, area, message, file);

    public static void Write(LogLevel level, string area, string message, string? file = null)
    {
        if (!_enabled) return;
        var entry = new LogEntry(DateTime.Now, level, area, message.TrimEnd(), file, CurrentUser.Value);
        try { Db.Use(c => Insert(c, entry)); }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { /* Logging darf die App nie stoppen */ }
        Written?.Invoke(entry);
    }
}
