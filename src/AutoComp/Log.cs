using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

namespace AutoComp;

public enum LogLevel { Detail, Info, Warnung, Fehler }

public record LogEntry(DateTime Time, LogLevel Level, string Area, string Message, string? File = null)
{
    [JsonIgnore] public string FirstLine => Message.Split('\n')[0];
    [JsonIgnore] public string? FileName => File is null ? null : Path.GetFileName(File);
}

/// <summary>Protokolliert alle Aktionen: in die Datenbank (Tabelle log) und live in <see cref="Entries"/>.</summary>
public static class Log
{
    public const string App = "App", Queue = "Warteschlange", Watcher = "Überwachung", Encoder = "Encoder",
        Settings = "Einstellungen", Tools = "Werkzeuge", Update = "Update";
    public static readonly string[] Areas = [App, Queue, Watcher, Encoder, Settings, Tools, Update];

    /// <summary>Tagesdateien bis Version 1.0.5 – werden beim ersten Start einmalig in die Datenbank übernommen.</summary>
    public static string LegacyDir { get; set; } = Path.Combine( // setzbar nur für Tests
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoComp", "logs");

    public const int RetentionDays = 30;
    const int MaxInMemory = 20_000; // ponytail: UI hält nur die neuesten 20k Einträge; ältere stehen weiter in der Datenbank

    /// <summary>Neueste zuerst. Nur auf dem UI-Thread verändern.</summary>
    public static ObservableCollection<LogEntry> Entries { get; } = [];

    static Dispatcher? _ui;

    /// <summary>Einmal beim Start auf dem UI-Thread, nach <see cref="Db.Open"/>. Ohne Init (z.B. in Tests) ist Logging ein No-op.</summary>
    public static void Init()
    {
        var imported = ImportLegacyFiles();
        var loaded = Db.Use(c =>
        {
            Db.Cmd(c, "DELETE FROM log WHERE time < $t", ("$t", Db.Time(DateTime.Now.AddDays(-RetentionDays)))).ExecuteNonQuery();
            using var r = Db.Cmd(c, "SELECT time, level, area, message, file FROM log ORDER BY time DESC, id DESC LIMIT $n",
                ("$n", MaxInMemory)).ExecuteReader();
            var list = new List<LogEntry>();
            while (r.Read())
                list.Add(new(Db.ParseTime(r.GetString(0)), (LogLevel)r.GetInt32(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
            return list;
        });
        foreach (var e in loaded) Entries.Add(e);
        _ui = Dispatcher.CurrentDispatcher;
        if (imported is { } n) Info(App, $"{n.Entries} Protokolleinträge aus {n.Files} Log-Dateien in die Datenbank übernommen");
    }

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
        Db.Cmd(c, "INSERT INTO log (time, level, area, message, file) VALUES ($t, $l, $a, $m, $f)",
            ("$t", Db.Time(e.Time)), ("$l", (int)e.Level), ("$a", e.Area), ("$m", e.Message), ("$f", e.File)).ExecuteNonQuery();

    public static void Detail(string area, string message, string? file = null) => Write(LogLevel.Detail, area, message, file);
    public static void Info(string area, string message, string? file = null) => Write(LogLevel.Info, area, message, file);
    public static void Warn(string area, string message, string? file = null) => Write(LogLevel.Warnung, area, message, file);
    public static void Error(string area, string message, string? file = null) => Write(LogLevel.Fehler, area, message, file);

    public static void Write(LogLevel level, string area, string message, string? file = null)
    {
        if (_ui is null) return;
        var entry = new LogEntry(DateTime.Now, level, area, message.TrimEnd(), file);
        try { Db.Use(c => Insert(c, entry)); }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { /* Logging darf die App nie stoppen */ }
        _ui.BeginInvoke(() =>
        {
            Entries.Insert(0, entry);
            if (Entries.Count > MaxInMemory) Entries.RemoveAt(Entries.Count - 1);
        });
    }
}
