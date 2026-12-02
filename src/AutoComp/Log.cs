using System.Collections.ObjectModel;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;

namespace AutoComp;

public enum LogLevel { Detail, Info, Warnung, Fehler }

public record LogEntry(DateTime Time, LogLevel Level, string Area, string Message, string? File = null)
{
    [JsonIgnore] public string FirstLine => Message.Split('\n')[0];
    [JsonIgnore] public string? FileName => File is null ? null : Path.GetFileName(File);
}

/// <summary>
/// Protokolliert alle Aktionen: als JSON-Zeile in Tagesdateien (%LocalAppData%\AutoComp\logs) und live in <see cref="Entries"/>.
/// </summary>
public static class Log
{
    public const string App = "App", Queue = "Warteschlange", Watcher = "Überwachung", Encoder = "Encoder",
        Settings = "Einstellungen", Tools = "Werkzeuge", Update = "Update";
    public static readonly string[] Areas = [App, Queue, Watcher, Encoder, Settings, Tools, Update];

    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoComp", "logs");

    const int RetentionDays = 30;
    const int MaxInMemory = 20_000; // ponytail: UI hält nur die neuesten 20k Einträge; ältere stehen weiter in den Dateien

    /// <summary>Neueste zuerst. Nur auf dem UI-Thread verändern.</summary>
    public static ObservableCollection<LogEntry> Entries { get; } = [];

    static Dispatcher? _ui;
    static readonly object FileLock = new();
    static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Umlaute lesbar in der Datei
    };

    /// <summary>Einmal beim Start auf dem UI-Thread. Ohne Init (z.B. in Tests) ist Logging ein No-op.</summary>
    public static void Init()
    {
        _ui = Dispatcher.CurrentDispatcher;
        Directory.CreateDirectory(Dir);
        var files = Directory.GetFiles(Dir, "autocomp-*.log").Order().ToList();
        foreach (var old in files.Where(f => File.GetLastWriteTime(f) < DateTime.Now.AddDays(-RetentionDays)))
            try { File.Delete(old); } catch (IOException) { }

        var loaded = new List<LogEntry>();
        foreach (var f in files.Where(File.Exists))
            foreach (var line in File.ReadLines(f))
                try { if (JsonSerializer.Deserialize<LogEntry>(line, Json) is { } e) loaded.Add(e); }
                catch (JsonException) { /* abgeschnittene Zeile, z.B. nach Absturz */ }
        foreach (var e in loaded.TakeLast(MaxInMemory).Reverse()) Entries.Add(e);
    }

    public static void Detail(string area, string message, string? file = null) => Write(LogLevel.Detail, area, message, file);
    public static void Info(string area, string message, string? file = null) => Write(LogLevel.Info, area, message, file);
    public static void Warn(string area, string message, string? file = null) => Write(LogLevel.Warnung, area, message, file);
    public static void Error(string area, string message, string? file = null) => Write(LogLevel.Fehler, area, message, file);

    public static void Write(LogLevel level, string area, string message, string? file = null)
    {
        if (_ui is null) return;
        var entry = new LogEntry(DateTime.Now, level, area, message.TrimEnd(), file);
        lock (FileLock)
        {
            try { File.AppendAllText(Path.Combine(Dir, $"autocomp-{entry.Time:yyyy-MM-dd}.log"), JsonSerializer.Serialize(entry, Json) + "\n"); }
            catch (IOException) { /* Logging darf die App nie stoppen */ }
        }
        _ui.BeginInvoke(() =>
        {
            Entries.Insert(0, entry);
            if (Entries.Count > MaxInMemory) Entries.RemoveAt(Entries.Count - 1);
        });
    }
}
