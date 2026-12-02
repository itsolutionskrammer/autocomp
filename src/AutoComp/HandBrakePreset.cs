using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoComp;

/// <summary>Import von HandBrake-Preset-Dateien (JSON-Export aus der HandBrake-GUI).</summary>
public static partial class HandBrakePreset
{
    public record Entry(string Name, string? Extension);

    /// <summary>Kopien der importierten Dateien – unabhängig vom Originalspeicherort, überleben Neuinstallation.</summary>
    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutoComp", "presets");

    /// <summary>Alle Presets der Datei, auch aus Unterordnern ("Folder": true / "ChildrenArray").</summary>
    public static List<Entry> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("PresetList", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Keine HandBrake-Preset-Datei (\"PresetList\" fehlt).");
        var result = new List<Entry>();
        Collect(list, result);
        return result;
    }

    static void Collect(JsonElement list, List<Entry> result)
    {
        foreach (var p in list.EnumerateArray())
        {
            if (p.TryGetProperty("Folder", out var f) && f.ValueKind == JsonValueKind.True)
            {
                if (p.TryGetProperty("ChildrenArray", out var children)) Collect(children, result);
                continue;
            }
            if (!p.TryGetProperty("PresetName", out var name) || name.GetString() is not { Length: > 0 } n) continue;
            var format = p.TryGetProperty("FileFormat", out var ff) ? ff.GetString() : null;
            result.Add(new Entry(n, format switch { "av_mkv" => "mkv", "av_mp4" => "mp4", "av_webm" => "webm", _ => null }));
        }
    }

    /// <summary>Liest die Presets der Datei des Profils; leer, wenn keine/fehlende Datei.</summary>
    public static List<Entry> ReadFor(Profile p)
    {
        try { return File.Exists(p.PresetFile) ? Parse(File.ReadAllText(p.PresetFile)) : []; }
        catch (Exception e) when (e is JsonException or InvalidDataException or IOException) { return []; }
    }

    /// <summary>Kopiert die Datei nach <see cref="Dir"/> und stellt das Profil auf HandBrake + erstes Preset um.</summary>
    public static List<Entry> Import(Profile p, string source)
    {
        var presets = Parse(File.ReadAllText(source));
        if (presets.Count == 0) throw new InvalidDataException("Die Datei enthält keine Presets.");

        Directory.CreateDirectory(Dir);
        var target = Path.Combine(Dir, Path.GetFileName(source));
        for (var i = 2; File.Exists(target) && !SameContent(target, source); i++)
            target = Path.Combine(Dir, $"{Path.GetFileNameWithoutExtension(source)} ({i}).json");
        if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            File.Copy(source, target, true);

        p.Engine = Engine.HandBrake;
        p.PresetFile = target;
        p.PresetName = presets[0].Name;
        if (presets[0].Extension is { } ext) p.OutputExtension = ext;
        p.Args = RemovePresetArgs(p.Args); // ein --preset in den Argumenten würde das importierte überschreiben
        Log.Info(Log.Settings, $"HandBrake-Preset-Datei importiert: {source} ({presets.Count} Preset(s): {string.Join(", ", presets.Select(x => x.Name))})");
        return presets;
    }

    public static string RemovePresetArgs(string args) => PresetArg().Replace(args, "").Trim();

    [GeneratedRegex("""(?<!\S)(?:--preset|-Z)(?:\s+|=)(?:"[^"]*"|\S+)""")]
    private static partial Regex PresetArg();

    static bool SameContent(string a, string b) => File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
}
