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

    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutoComp", "settings.json");

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static Settings Load(out bool firstRun)
    {
        firstRun = !File.Exists(FilePath);
        if (firstRun) return Defaults();
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? Defaults(); }
        catch (JsonException)
        {
            // Kaputte Datei nicht stillschweigend überschreiben: sichern, dann mit Standardwerten weiter.
            File.Copy(FilePath, FilePath + ".bak", true);
            return Defaults();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, true);
    }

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
