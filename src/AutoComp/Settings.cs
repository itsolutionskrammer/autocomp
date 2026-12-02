using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoComp;

public enum Engine { HandBrake, Ffmpeg }
public enum AppTheme { System, Hell, Dunkel }

public abstract class Bindable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise(name);
    }

    protected void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Komprimier-Einstellungen für eine Gruppe von Containern (Dateiendungen).</summary>
public class Profile : Bindable
{
    string _name = "Neues Profil", _extensions = "mkv", _args = "", _outputExtension = "mkv",
        _tag = "comment=autocomp", _renamePattern = "{name}";
    Engine _engine;

    public string Name { get => _name; set => Set(ref _name, value); }
    /// <summary>Kommagetrennt, z.B. "mp4, mov".</summary>
    public string Extensions { get => _extensions; set => Set(ref _extensions, value); }
    public Engine Engine { get => _engine; set => Set(ref _engine, value); }
    public string Args { get => _args; set => Set(ref _args, value); }
    public string OutputExtension { get => _outputExtension; set => Set(ref _outputExtension, value); }
    /// <summary>key=value, leer = kein Tag.</summary>
    public string Tag { get => _tag; set => Set(ref _tag, value); }
    /// <summary>Platzhalter: {name} {ext} {date} {profile}. Leer = {name}.</summary>
    public string RenamePattern { get => _renamePattern; set => Set(ref _renamePattern, value); }
    /// <summary>Importierte HandBrake-Preset-Datei (Kopie unter %AppData%\AutoComp\presets); leer = keine.</summary>
    public string PresetFile { get => _presetFile; set => Set(ref _presetFile, value); }
    public string PresetName { get => _presetName; set => Set(ref _presetName, value); }
    string _presetFile = "", _presetName = "";

    public bool Matches(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.');
        return ext.Length > 0 && Extensions.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(e => e.TrimStart('.').Equals(ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>(key, value) oder null, wenn kein gültiger Tag konfiguriert ist.</summary>
    public (string Key, string Value)? ParsedTag()
    {
        var i = Tag.IndexOf('=');
        return i > 0 ? (Tag[..i].Trim(), Tag[(i + 1)..].Trim()) : null;
    }
}

public class WatchFolder : Bindable
{
    string _path = "";
    bool _recursive = true;
    public string Path { get => _path; set => Set(ref _path, value); }
    public bool Recursive { get => _recursive; set => Set(ref _recursive, value); }
}

public class Settings
{
    public ObservableCollection<Profile> Profiles { get; set; } = [];
    public ObservableCollection<WatchFolder> Folders { get; set; } = [];
    /// <summary>Leer = neben der Originaldatei.</summary>
    public string OutputFolder { get; set; } = "";
    /// <summary>Original nach Erfolg in den Papierkorb verschieben.</summary>
    public bool DeleteOriginal { get; set; }
    public bool DiscardIfLarger { get; set; } = true;
    public double MinSizeMb { get; set; } = 1;
    public string HandBrakePath { get; set; } = "";
    public string FfmpegPath { get; set; } = "";
    public AppTheme Theme { get; set; }

    [JsonIgnore] public string FfprobePath => Path.Combine(Path.GetDirectoryName(FfmpegPath) ?? "", "ffprobe.exe");

    public Profile? ProfileFor(string path) => Profiles.FirstOrDefault(p => p.Matches(path));

    /// <summary>Speicherort bis Version 1.0.5 – wird beim ersten Start einmalig übernommen und dann umbenannt.</summary>
    static string LegacyFile => Path.Combine(Db.Dir, "settings.json");

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static Settings Load(out bool firstRun)
    {
        var json = Db.Use(c => Db.Cmd(c, "SELECT json FROM settings WHERE id = 1").ExecuteScalar() as string);
        if (json is null && File.Exists(LegacyFile))
        {
            json = File.ReadAllText(LegacyFile);
            Store(json);
            File.Move(LegacyFile, LegacyFile + ".übernommen", true); // erst nach dem Speichern; bleibt als Sicherung liegen
            Log.Info(Log.Settings, "settings.json in die Datenbank übernommen (Original bleibt als settings.json.übernommen erhalten)");
        }

        firstRun = json is null;
        Settings s;
        if (json is null) s = Defaults();
        else
        {
            try { s = JsonSerializer.Deserialize<Settings>(json, Json) ?? Defaults(); }
            catch (JsonException ex)
            {
                // Kaputte Einstellungen nicht stillschweigend überschreiben: sichern, dann mit Standardwerten weiter.
                var bak = Path.Combine(Db.Dir, $"einstellungen-unlesbar-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.WriteAllText(bak, json);
                Log.Warn(Log.Settings, $"Einstellungen unlesbar ({ex.Message}) – gesichert als {bak}, Standardwerte geladen.");
                s = Defaults();
            }
        }
        s.Changes(); // Ausgangsstand für das Änderungsprotokoll
        return s;
    }

    public void Save()
    {
        foreach (var change in Changes()) Log.Info(Log.Settings, change);
        Store(JsonSerializer.Serialize(this, Json));
    }

    static void Store(string json) => Db.Use(c => Db.Cmd(c,
        "INSERT INTO settings (id, json, updated) VALUES (1, $j, $t) ON CONFLICT (id) DO UPDATE SET json = $j, updated = $t",
        ("$j", json), ("$t", Db.Time(DateTime.Now))).ExecuteNonQuery());

    // ---------- Änderungsprotokoll ----------

    record Snapshot(string Kind, string Name, Dictionary<string, string> Values);
    Dictionary<object, Snapshot>? _snapshot;

    static readonly Dictionary<string, string> Labels = new()
    {
        ["OutputFolder"] = "Ausgabeordner", ["DeleteOriginal"] = "Original in Papierkorb", ["DiscardIfLarger"] = "Größeres Ergebnis verwerfen",
        ["MinSizeMb"] = "Mindestgröße (MB)", ["HandBrakePath"] = "HandBrakeCLI-Pfad", ["FfmpegPath"] = "ffmpeg-Pfad", ["Theme"] = "Design",
        ["Extensions"] = "Container", ["Engine"] = "Werkzeug", ["Args"] = "Argumente", ["OutputExtension"] = "Ausgabe-Container",
        ["RenamePattern"] = "Umbenennung", ["PresetFile"] = "HandBrake-Preset-Datei", ["PresetName"] = "HandBrake-Preset",["Recursive"] = "Unterordner", ["Path"] = "Pfad",
    };

    /// <summary>Beschreibt alle Änderungen seit dem letzten Aufruf (erster Aufruf: nur Ausgangsstand merken).</summary>
    public List<string> Changes()
    {
        var now = new Dictionary<object, Snapshot>(ReferenceEqualityComparer.Instance) { [this] = Snap(this, "Einstellung", "") };
        foreach (var p in Profiles) now[p] = Snap(p, "Profil", p.Name);
        foreach (var f in Folders) now[f] = Snap(f, "Überwachter Ordner", f.Path);

        var changes = new List<string>();
        if (_snapshot is not null)
        {
            foreach (var (obj, cur) in now)
            {
                if (!_snapshot.TryGetValue(obj, out var old)) { changes.Add($"{cur.Kind} hinzugefügt: {cur.Name}"); continue; }
                foreach (var (key, value) in cur.Values)
                    if (old.Values[key] != value)
                        changes.Add((cur.Kind == "Einstellung" ? "" : $"{cur.Kind} „{cur.Name}“ – ")
                                    + $"{Labels.GetValueOrDefault(key, key)}: „{old.Values[key]}“ → „{value}“");
            }
            foreach (var (obj, old) in _snapshot)
                if (!now.ContainsKey(obj)) changes.Add($"{old.Kind} entfernt: {old.Name}");
        }
        _snapshot = now;
        return changes;
    }

    static Snapshot Snap(object o, string kind, string name) => new(kind, name, o.GetType().GetProperties()
        .Where(p => p.CanWrite && (p.PropertyType == typeof(string) || p.PropertyType.IsValueType))
        .ToDictionary(p => p.Name, p => Convert.ToString(p.GetValue(o), System.Globalization.CultureInfo.InvariantCulture) ?? ""));

    static Settings Defaults()
    {
        var s = new Settings();
        s.Profiles.Add(new Profile
        {
            Name = "MKV → H.265 (HandBrake)", Extensions = "mkv", Engine = Engine.HandBrake,
            Args = "--preset \"H.265 MKV 1080p30\" --all-audio --all-subtitles", OutputExtension = "mkv",
        });
        s.Profiles.Add(new Profile
        {
            Name = "MP4/MOV → H.264 (ffmpeg)", Extensions = "mp4, mov, m4v", Engine = Engine.Ffmpeg,
            Args = "-c:v libx264 -crf 23 -preset medium -c:a aac -b:a 160k", OutputExtension = "mp4",
        });
        s.Profiles.Add(new Profile
        {
            Name = "AVI/WMV → MP4 (HandBrake)", Extensions = "avi, wmv, mpg, mpeg", Engine = Engine.HandBrake,
            Args = "--preset \"Fast 1080p30\"", OutputExtension = "mp4",
        });
        if (Tools.Find("HandBrakeCLI.exe") is { } hb) s.HandBrakePath = hb;
        if (Tools.Find("ffmpeg.exe") is { } ff) s.FfmpegPath = ff;
        return s;
    }
}
