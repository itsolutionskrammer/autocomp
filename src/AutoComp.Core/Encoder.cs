using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

namespace AutoComp;

public enum JobState { Waiting, Running, Done, Skipped, Failed, Canceled }

public class Job(string input) : Bindable
{
    JobState _state;
    string _status = "Wartet";
    double _progress;
    string _detail = "";

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Input { get; } = input;
    /// <summary>AutoComp-Benutzer, der die Datei eingereiht hat; null = Überwachung/Scan.</summary>
    public string? User { get; init; }
    public string FileName => Path.GetFileName(Input);
    public JobState State { get => _state; set { Set(ref _state, value); Raise(nameof(IsFinished)); } }
    public string Status { get => _status; set => Set(ref _status, value); }
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public CancellationTokenSource Cts { get; } = new();

    // Für die Statistik
    public string? ProfileName { get; set; }
    public Engine? Engine { get; set; }
    public DateTime? EncodeStarted { get; set; }
    public long InSize { get; set; }
    public long? OutSize { get; set; }

    Task<bool>? _tagProbe;
    /// <summary>Tag-Prüfung genau einmal pro Job – wer zuerst fragt (Scan oder Encoder), startet sie, der andere wartet aufs selbe Ergebnis.</summary>
    public Task<bool> TagProbe(Func<Task<bool>> probe)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _tagProbe, tcs.Task, null) is { } running) return running;
        _ = Run();
        return tcs.Task;

        async Task Run()
        {
            try { tcs.SetResult(await probe()); }
            catch (Exception ex)
            {
                _ = Interlocked.CompareExchange(ref _tagProbe, null, tcs.Task); // Fehlschlag nicht merken – der nächste fragt neu
                tcs.SetException(ex);
            }
        }
    }
    int _claimed;
    /// <summary>Genau einer gewinnt: Encoder (startet den Job) oder Scan (entfernt ihn als bereits komprimiert).</summary>
    public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

    public bool IsFinished => State is JobState.Done or JobState.Skipped or JobState.Failed or JobState.Canceled;

    public void Finish(JobState state, string status)
    {
        State = state;
        Status = status;
        if (state == JobState.Done) Progress = 100;
        Log.Write(state switch { JobState.Failed => LogLevel.Fehler, JobState.Canceled => LogLevel.Warnung, _ => LogLevel.Info },
            Log.Queue, status, Input);
        try { Stats.Record(this); }
        catch (Exception ex) { Log.Error(Log.App, "Statistik konnte nicht gespeichert werden: " + ex.Message, Input); }
    }
}

public static partial class Encoder
{
    public const string TmpMarker = ".autocomp.tmp.";
    /// <summary>Tag-Wert für Originale, deren Ergebnis nicht kleiner war – Scan und Überwachung überspringen sie, von Hand eingereiht werden sie neu versucht.</summary>
    public const string NotCompressed = "nonComprimated";

    // ---------- reine Hilfsfunktionen (getestet) ----------

    public static string OutputName(string pattern, string input, string profileName, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(pattern)) pattern = "{name}";
        var name = pattern
            .Replace("{name}", Path.GetFileNameWithoutExtension(input))
            .Replace("{ext}", Path.GetExtension(input).TrimStart('.'))
            .Replace("{date}", now.ToString("yyyy-MM-dd"))
            .Replace("{profile}", profileName);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Trim();
    }

    /// <param name="gpu">Hersteller für <see cref="Profile.Gpu"/>; null = Prozessor (Argumente unverändert).</param>
    public static string EncodeArgs(Profile p, string input, string output, GpuVendor? gpu = null)
    {
        var args = gpu is null || p.Gpu == GpuCodec.Aus ? p.Args.Trim() : Gpu.Args(p.Engine, p.Args, p.Gpu, gpu);
        return p.Engine switch
        {
        Engine.HandBrake => string.Join(" ", new[]
        {
            $"-i {Q(input)} -o {Q(output)}",
            UsesPresetFile(p) ? $"--preset-import-file {Q(p.PresetFile)} --preset {Q(p.PresetName)}" : "",
            args, // nach dem Preset: zusätzliche Optionen überschreiben einzelne Preset-Werte
            HandBrakeFormat(p.OutputExtension),
        }.Where(s => s.Length > 0)),
            _ => $"-hide_banner -nostdin -y -i {Q(input)} {args} -progress pipe:1 -nostats {Q(output)}",
        };
    }

    /// <summary>Schlüssel, die MP4/MOV nativ speichert – Windows-Explorer & Co. zeigen sie an (comment = „Kommentare“).</summary>
    static readonly HashSet<string> Mp4StandardKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "title", "artist", "album_artist", "album", "comment", "description", "synopsis", "genre", "date", "year",
        "composer", "copyright", "grouping", "lyrics", "keywords", "show", "episode_id", "network", "track", "disc",
    };

    public static string TagArgs(string input, string output, string key, string value)
    {
        // use_metadata_tags nur für eigene Schlüssel: es schreibt ein Format, das der Explorer nicht liest.
        var custom = Path.GetExtension(output).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" && !Mp4StandardKeys.Contains(key);
        return $"-hide_banner -nostdin -y -i {Q(input)} -map 0 -c copy -metadata {Q($"{key}={value}")}"
             + (custom ? " -movflags use_metadata_tags" : "") + $" {Q(output)}";
    }

    /// <summary>HandBrakeCLI: "Encoding: task 1 of 1, 45.67 % (…)"</summary>
    public static double? ParseHandBrakeProgress(string line)
    {
        var m = HandBrakeProgress().Match(line);
        return m.Success ? double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture) : null;
    }

    /// <summary>ffmpeg -progress: "out_time_us=12345678"</summary>
    public static double? ParseFfmpegProgress(string line, double durationSec) =>
        durationSec > 0 && line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us)
            ? Math.Clamp(us / 1e6 / durationSec * 100, 0, 100)
            : null;

    [GeneratedRegex(@"Encoding:.*?(\d+(?:[.,]\d+)?) %")]
    private static partial Regex HandBrakeProgress();

    public static bool UsesPresetFile(Profile p) =>
        p.Engine == Engine.HandBrake && p.PresetFile.Length > 0 && p.PresetName.Length > 0;

    static string Q(string s) => "\"" + s.Replace("\"", "") + "\"";

    static string HandBrakeFormat(string ext) => ext.TrimStart('.').ToLowerInvariant() switch
    {
        "mkv" => "--format av_mkv",
        "mp4" or "m4v" => "--format av_mp4",
        "webm" => "--format av_webm",
        _ => "",
    };

    // ---------- Ausführung ----------

    public static async Task Run(Job job, Profile p, Settings s, Action<string> markProduced)
    {
        var ct = job.Cts.Token;
        var input = job.Input;
        var exe = p.Engine == Engine.HandBrake ? s.HandBrakePath : s.FfmpegPath;
        if (!File.Exists(exe)) throw new FileNotFoundException($"{p.Engine} nicht gefunden – Pfad in den Einstellungen prüfen.");
        if (!File.Exists(s.FfprobePath)) throw new FileNotFoundException("ffprobe nicht gefunden (muss neben ffmpeg liegen).");
        if (UsesPresetFile(p) && !File.Exists(p.PresetFile))
            throw new FileNotFoundException($"HandBrake-Preset-Datei fehlt: {p.PresetFile} – im Profil „{p.Name}“ neu importieren.");
        Log.Info(Log.Encoder, $"Start mit Profil „{p.Name}“ ({p.Engine})", input);

        job.Status = "Warte bis Datei vollständig ist …";
        Log.Detail(Log.Encoder, "Warte, bis die Datei vollständig geschrieben ist", input);
        await WaitUntilStable(input, ct);

        var inSize = new FileInfo(input).Length;
        if (inSize < s.MinSizeMb * 1024 * 1024) { job.Finish(JobState.Skipped, "Übersprungen: kleiner als Mindestgröße"); return; }

        var tag = p.ParsedTag();
        if (tag is { } t && await TagOnce(job, s, t))
        {
            job.Finish(JobState.Skipped, "Übersprungen: bereits komprimiert oder nicht verkleinerbar (Tag vorhanden)");
            return;
        }

        var dir = string.IsNullOrWhiteSpace(s.OutputFolder) ? Path.GetDirectoryName(input)! : s.OutputFolder;
        Directory.CreateDirectory(dir);
        var ext = p.OutputExtension.TrimStart('.');
        var name = OutputName(p.RenamePattern, input, p.Name, DateTime.Now);
        var tmpEncode = Path.Combine(dir, $"{name}{TmpMarker}{ext}");
        var tmpTagged = Path.Combine(dir, $"{name}{TmpMarker}tag.{ext}");
        var keepTmp = false;

        try
        {
            job.ProfileName = p.Name;
            job.Engine = p.Engine;
            job.InSize = inSize;
            job.EncodeStarted = DateTime.Now; // ab hier zählt der Job in der Statistik
            var inDuration = await Duration(s, input);
            GpuVendor? gpu = null;
            if (p.Gpu != GpuCodec.Aus)
            {
                gpu = (await Gpu.Detect(s.FfmpegPath)).GetValueOrDefault(p.Gpu);
                if (gpu is null) Log.Warn(Log.Encoder, $"Grafikkarte kann {Gpu.Label(p.Gpu)} nicht – komprimiere mit dem Prozessor", input);
                else Log.Info(Log.Encoder, $"Grafikkarte: {gpu.Name} ({Gpu.Label(p.Gpu)})", input);
            }
            job.Status = gpu is null ? "Komprimiere …" : "Komprimiere mit Grafikkarte …";
            var log = await RunProcess(exe, EncodeArgs(p, input, tmpEncode, gpu), line =>
            {
                var pct = p.Engine == Engine.HandBrake ? ParseHandBrakeProgress(line) : ParseFfmpegProgress(line, inDuration);
                if (pct is { } v) job.Progress = v;
            }, ct, input);
            if (!File.Exists(tmpEncode)) throw new IOException("Encoder hat keine Ausgabedatei erzeugt.\n" + log);

            var result = tmpEncode;
            if (tag is { } tg)
            {
                // tmpEncode bleibt bis finally liegen und wird dort entfernt.
                job.Status = "Setze Tag …";
                await RunProcess(s.FfmpegPath, TagArgs(tmpEncode, tmpTagged, tg.Key, tg.Value), null, ct, input);
                Log.Info(Log.Encoder, $"Tag gesetzt: {tg.Key}={tg.Value}", input);
                result = tmpTagged;
            }

            var outDuration = await Duration(s, result);
            if (inDuration > 0 && Math.Abs(outDuration - inDuration) > 2)
                throw new IOException($"Dauer passt nicht (Original {inDuration:0.0}s, Ergebnis {outDuration:0.0}s) – Original bleibt unverändert.");

            var outSize = new FileInfo(result).Length;
            job.OutSize = outSize;
            job.Detail = $"{Mb(inSize)} → {Mb(outSize)} ({100.0 * outSize / inSize:0}%)";
            Log.Info(Log.Encoder, $"Größe: {job.Detail}, Dauer {outDuration:0.0}s", input);
            if (s.DiscardIfLarger && outSize >= inSize)
            {
                var marked = tag is { } tk && await MarkNotCompressed(job, s, tk.Key, inDuration, ct);
                job.Finish(JobState.Skipped, "Verworfen: Ergebnis nicht kleiner als Original" + (marked ? $" · Tag {tag!.Value.Key}={NotCompressed}" : ""));
                return;
            }

            var final = Path.Combine(dir, $"{name}.{ext}");
            var replacesInput = string.Equals(Path.GetFullPath(final), Path.GetFullPath(input), StringComparison.OrdinalIgnoreCase);
            var overwrites = File.Exists(final);
            var recycle = s.DeleteOriginal && !replacesInput && OnFixedDrive(input);
            if (s.DeleteOriginal && !replacesInput && !recycle)
                Log.Warn(Log.Encoder, OperatingSystem.IsWindows() ? "Original bleibt erhalten: Netz-/Wechsellaufwerk ohne Papierkorb." : "Original bleibt erhalten: Linux-Server ohne Papierkorb.", input);

            // Ab hier nichts mehr löschen: Ergebnis ist geprüft (Dauer), Original wird ggf. gleich ersetzt.
            keepTmp = true;
            markProduced(final);
            // Gleicher Zielname → vorhandene Datei (auch das Original) wird ersetzt. Temp liegt im Zielordner,
            // also gleiches Laufwerk: der Austausch ist atomar, es gibt keinen Moment ohne Datei.
            File.Move(result, final, overwrite: true);
            Log.Info(Log.Encoder, (replacesInput ? "Original überschrieben: " : overwrites ? "Vorhandene Datei überschrieben: " : "Gespeichert als ") + final, input);
            if (tag is { } produced) KnownFiles.Remember(final, produced); // nächster Scan überspringt sie ohne ffprobe
            if (recycle) recycle = Recycle(input);

            job.Finish(JobState.Done, $"Fertig → {Path.GetFileName(final)}"
                + (replacesInput ? " (Original ersetzt)" : overwrites ? " (überschrieben)" : "")
                + (recycle ? " (Original im Papierkorb)" : "")
                + (tag is { } done ? $" · Tag {done.Key}={done.Value}" : ""));
        }
        finally
        {
            // Ungetaggte Zwischendatei ist beim Taggen immer Abfall; das Ergebnis nur, solange nicht übernommen.
            if (!keepTmp || tag is not null) TryDelete(tmpEncode);
            if (!keepTmp) TryDelete(tmpTagged);
        }
    }

    static async Task WaitUntilStable(string path, CancellationToken ct)
    {
        // FileShare.Read: schlägt fehl, solange jemand schreibt – lässt aber Leser (ffprobe des Scans) zu.
        // Schnellweg für vorhandene Dateien (Scan): länger unverändert und exklusiv zu öffnen = fertig geschrieben.
        if (File.Exists(path) && File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddSeconds(-10))
            try { using var _ = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); return; }
            catch (IOException) { /* wird noch geschrieben (z.B. Kopie mit altem Zeitstempel) */ }

        long last = -1;
        while (true)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Datei ist nicht mehr vorhanden.");
            var size = new FileInfo(path).Length;
            if (size == last && size > 0)
            {
                try { using var _ = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); return; }
                catch (IOException) { /* wird noch geschrieben */ }
            }
            last = size;
            await Task.Delay(2000, ct);
        }
    }

    static async Task<double> Duration(Settings s, string file)
    {
        var output = await RunProcess(s.FfprobePath, $"-v error -show_entries format=duration -of default=nw=1:nk=1 {Q(file)}", null, default, file);
        return double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }

    /// <summary>
    /// Original bekommt den Tag <see cref="NotCompressed"/> (verlustfreies Umverpacken, Änderungsdatum bleibt), damit es nicht bei jedem Scan
    /// erneut komprimiert wird. Schlägt etwas fehl, bleibt das Original unverändert.
    /// </summary>
    static async Task<bool> MarkNotCompressed(Job job, Settings s, string key, double inDuration, CancellationToken ct)
    {
        var input = job.Input;
        var tmp = Path.Combine(Path.GetDirectoryName(input)!, Path.GetFileNameWithoutExtension(input) + TmpMarker + "mark" + Path.GetExtension(input));
        try
        {
            job.Status = "Markiere Original …";
            var mtime = File.GetLastWriteTimeUtc(input);
            await RunProcess(s.FfmpegPath, TagArgs(input, tmp, key, NotCompressed), null, ct, input);
            if (inDuration > 0 && Math.Abs(await Duration(s, tmp) - inDuration) > 2) throw new IOException("Dauer der umverpackten Datei passt nicht.");
            File.Move(tmp, input, overwrite: true); // gleicher Ordner: atomarer Austausch
            File.SetLastWriteTimeUtc(input, mtime);
            KnownFiles.Remember(input, (key, NotCompressed));
            Log.Info(Log.Encoder, $"Original markiert: {key}={NotCompressed} – wird beim Scan übersprungen", input);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(Log.Encoder, "Original konnte nicht markiert werden (bleibt unverändert): " + ex.Message, input);
            return false;
        }
        finally { TryDelete(tmp); }
    }

    /// <summary>Teilt die Prüfung mit dem Scan; ist dessen Prüfung fehlgeschlagen (z.B. Datei war noch unfertig), selbst neu prüfen.</summary>
    static async Task<bool> TagOnce(Job job, Settings s, (string Key, string Value) tag)
    {
        var retry = job.User is not null; // von Hand eingereiht: „nicht verkleinerbar“ erneut versuchen
        try { return await job.TagProbe(() => HasTag(s, job.Input, tag, notCompressedToo: !retry)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return await HasTag(s, job.Input, tag, notCompressedToo: !retry); }
    }

    /// <summary>true = Datei überspringen: trägt den Tag des Profils (oder <see cref="NotCompressed"/>). Merkt sich das Ergebnis für den nächsten Scan.</summary>
    public static async Task<bool> HasTag(Settings s, string file, (string Key, string Value) tag, bool notCompressedToo = true)
    {
        var value = await ReadTag(s, file, tag.Key);
        if (value != tag.Value && !(notCompressedToo && value == NotCompressed)) return false;
        KnownFiles.Remember(file, (tag.Key, value));
        return true;
    }

    static async Task<string?> ReadTag(Settings s, string file, string key)
    {
        var output = await RunProcess(s.FfprobePath, $"-v error -show_entries format_tags -of default=nw=1 {Q(file)}", null, default, file);
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            var kv = line.StartsWith("TAG:") ? line[4..] : line;
            var i = kv.IndexOf('=');
            if (i > 0 && kv[..i].Equals(key, StringComparison.OrdinalIgnoreCase)) return kv[(i + 1)..];
        }
        return null;
    }

    /// <summary>Startet ein Tool, liefert stdout+stderr. Wirft bei Exitcode ≠ 0.</summary>
    static async Task<string> RunProcess(string exe, string args, Action<string>? onLine, CancellationToken ct, string? file = null)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        Log.Detail(Log.Encoder, $"Starte: {Path.GetFileName(exe)} {args}", file);
        using var proc = new Process { StartInfo = psi };
        var log = new StringBuilder();
        var tail = new Queue<string>(); // letzte Zeilen für Fehlermeldung + Protokoll
        void Handle(string? line)
        {
            if (line is null) return;
            onLine?.Invoke(line);
            lock (log)
            {
                log.AppendLine(line);
                tail.Enqueue(line);
                if (tail.Count > 300) tail.Dequeue();
            }
        }
        proc.OutputDataReceived += (_, e) => Handle(e.Data);
        proc.ErrorDataReceived += (_, e) => Handle(e.Data);
        proc.Start();
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* Prozess evtl. schon beendet */ }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        try { await proc.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
            await proc.WaitForExitAsync();
            throw;
        }
        if (proc.ExitCode != 0)
        {
            Log.Detail(Log.Encoder, $"Ausgabe von {Path.GetFileName(exe)} (letzte {tail.Count} Zeilen):\n" + string.Join("\n", tail), file);
            // Grund in die erste Zeile: Liste und Protokoll-Tabelle zeigen nur diese.
            var reason = tail.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "keine Ausgabe";
            if (file is not null) reason = reason.Replace(file + ": ", ""); // ffprobe/ffmpeg stellen den Pfad voran
            throw new IOException($"{Path.GetFileName(exe)} beendet mit Code {proc.ExitCode}: {reason}\n" + string.Join("\n", tail.TakeLast(15)));
        }
        return log.ToString();
    }

    static bool OnFixedDrive(string path)
    {
        // Netz- und Wechsellaufwerke haben keinen Papierkorb – dort würde "löschen" endgültig löschen.
        if (!OperatingSystem.IsWindows()) return false; // Papierkorb nur über die Windows-Shell
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        return root is { Length: > 0 } && !root.StartsWith(@"\\") && new DriveInfo(root).DriveType == DriveType.Fixed;
    }

    // Ohne jede Oberfläche: der Server läuft in Sitzung 0, ein Fehlerdialog dort würde unsichtbar hängen.
    static bool Recycle(string path)
    {
        var op = new ShFileOp { Func = 3 /* FO_DELETE */, From = path + "\0\0", Flags = 0x40 | 0x10 | 0x400 | 0x4 /* ALLOWUNDO|NOCONFIRMATION|NOERRORUI|SILENT */ };
        var rc = SHFileOperation(ref op);
        if (rc != 0 || op.Aborted)
        {
            Log.Warn(Log.Encoder, $"Original konnte nicht in den Papierkorb verschoben werden (Code {rc}) – bleibt erhalten.", path);
            return false;
        }
        Log.Info(Log.Encoder, "Original in den Papierkorb verschoben", path);
        return true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShFileOp
    {
        public IntPtr Hwnd; public uint Func; public string From; public string? To; public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted; public IntPtr NameMappings; public string? Title;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref ShFileOp op);

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    static string Mb(long bytes) => $"{bytes / 1024.0 / 1024.0:0.0} MB";
}
