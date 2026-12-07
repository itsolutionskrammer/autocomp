using System.IO;
using System.Threading.Channels;

namespace AutoComp;

/// <summary>Warteschlange (ein Job gleichzeitig) + Überwachung der Eingangsordner.</summary>
public class JobQueue
{
    public const string Manual = "manuell", Watched = "Überwachung", Scan = "Scan";

    readonly List<Job> _jobs = [];

    /// <summary>Momentaufnahme (thread-sicher).</summary>
    public List<Job> Jobs { get { lock (_jobs) return [.. _jobs]; } }

    /// <summary>Liste geändert – Änderungen einzelner Jobs meldet <see cref="Job"/> selbst (PropertyChanged).</summary>
    public event Action<Job>? JobAdded, JobRemoved;
    public event Action? PausedChanged;

    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            Log.Info(Log.Queue, value ? "Warteschlange pausiert" : "Warteschlange fortgesetzt");
            PausedChanged?.Invoke();
        }
    }

    readonly Settings _settings;
    readonly Channel<Job> _channel = Channel.CreateUnbounded<Job>();
    readonly List<FileSystemWatcher> _watchers = [];
    // Von uns erzeugte Dateien – sonst würde die Überwachung sie erneut komprimieren.
    readonly HashSet<string> _produced = new(StringComparer.OrdinalIgnoreCase);
    string? _watchSignature;
    bool _paused;

    /// <summary>Linux-Server: Abstand der regelmäßigen Scans (statt Ordnerüberwachung).</summary>
    public static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(5);

    public JobQueue(Settings settings)
    {
        _settings = settings;
        _ = Task.Run(Loop);
    }

    /// <summary>Datei oder Ordner (rekursiv) einreihen; Dateien ohne passendes Profil werden ignoriert.</summary>
    public void Add(string path, string source = Manual)
    {
        if (Directory.Exists(path))
        {
            Log.Info(Log.Queue, $"Ordner hinzugefügt ({source}): {path}");
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) AddFile(f, source);
            return;
        }
        if (!File.Exists(path)) { Log.Warn(Log.Queue, $"Nicht gefunden ({source}): {path}"); return; }
        AddFile(path, source);
    }

    /// <summary>Eingereihter Job oder null (ignoriert/schon drin).</summary>
    Job? AddFile(string path, string source)
    {
        if (path.Contains(Encoder.TmpMarker, StringComparison.OrdinalIgnoreCase)) return null; // eigene Zwischendateien, nicht loggen
        if (_settings.ProfileFor(path) is null)
        {
            Log.Detail(Log.Queue, $"Ignoriert ({source}): kein Profil für diesen Container", path);
            return null;
        }
        lock (_produced)
            if (_produced.Contains(path))
            {
                Log.Detail(Log.Queue, "Ignoriert: von AutoComp erzeugte Datei", path);
                return null;
            }

        Job job;
        lock (_jobs)
        {
            if (_jobs.Any(j => !j.IsFinished && string.Equals(j.Input, path, StringComparison.OrdinalIgnoreCase)))
            {
                Log.Detail(Log.Queue, "Bereits in der Warteschlange", path);
                return null;
            }
            job = new Job(path) { User = Log.CurrentUser.Value };
            _jobs.Add(job);
        }
        JobAdded?.Invoke(job);
        _channel.Writer.TryWrite(job);
        Log.Info(Log.Queue, $"Hinzugefügt ({source})", path);
        return job;
    }

    public void Cancel(Job job)
    {
        Log.Info(Log.Queue, "Abbruch angefordert", job.Input);
        job.Cts.Cancel();
        if (job.State == JobState.Waiting) job.Finish(JobState.Canceled, "Abgebrochen");
    }

    public Job? Find(Guid id) { lock (_jobs) return _jobs.FirstOrDefault(j => j.Id == id); }

    void Remove(Job job)
    {
        lock (_jobs) if (!_jobs.Remove(job)) return;
        JobRemoved?.Invoke(job);
    }

    public void ClearFinished()
    {
        var done = Jobs.Where(j => j.IsFinished).ToList();
        foreach (var j in done) Remove(j);
        Log.Detail(Log.Queue, $"{done.Count} erledigte Einträge aus der Liste entfernt");
    }

    /// <summary>
    /// Nur wenn sich Ordner geändert haben (wird bei jedem Speichern der Einstellungen aufgerufen).
    /// Linux: keine Überwachung – inotify meldet auf SMB-Freigaben nur Änderungen dieses Rechners und müsste dafür beim Start
    /// jeden Unterordner über das Netz einzeln anmelden (dauert bei großen Freigaben Minuten); dort scannt der Server regelmäßig.
    /// </summary>
    public void RestartWatchers()
    {
        var signature = string.Join("|", Folders().Select(f => $"{f.Path}:{f.Recursive}:{Directory.Exists(f.Path)}"));
        if (signature == _watchSignature) return;
        _watchSignature = signature;

        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();

        foreach (var folder in Folders())
        {
            if (!Directory.Exists(folder.Path))
            {
                Log.Warn(Log.Watcher, $"Ordner nicht gefunden, wird nicht überwacht: {folder.Path}");
                continue;
            }
            if (!OperatingSystem.IsWindows()) continue;
            var w = new FileSystemWatcher(folder.Path)
            {
                IncludeSubdirectories = folder.Recursive,
                NotifyFilter = NotifyFilters.FileName,
                InternalBufferSize = 64 * 1024,
            };
            w.Created += (_, e) => Add(e.FullPath, Watched);
            w.Renamed += (_, e) => Add(e.FullPath, Watched);
            w.Error += (_, e) =>
            {
                _watchSignature = null; // beim nächsten Speichern neu aufbauen
                Log.Error(Log.Watcher, $"Überwachung von {folder.Path} gestört: {e.GetException().Message} – ggf. „Ordner jetzt scannen“ ausführen.");
            };
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
        }
        if (!OperatingSystem.IsWindows())
        {
            var folders = Folders().Where(f => Directory.Exists(f.Path)).ToList();
            Log.Info(Log.Watcher, folders.Count == 0 ? "Keine Ordner überwacht"
                : $"Scanne alle {ScanInterval.TotalMinutes:0} Minuten: " + string.Join(", ", folders.Select(f => f.Path + (f.Recursive ? " (mit Unterordnern)" : ""))));
            return;
        }
        Log.Info(Log.Watcher, _watchers.Count == 0
            ? "Keine Ordner überwacht"
            : "Überwache: " + string.Join(", ", _watchers.Select(w => w.Path + (w.IncludeSubdirectories ? " (mit Unterordnern)" : ""))));
    }

    /// <summary>Bereits vorhandene Dateien in den überwachten Ordnern einreihen (bereits getaggte werden übersprungen).</summary>
    /// <param name="periodic">Regelmäßiger Scan (Linux, SMB): still, wenn nichts Neues da ist; Dateien mit Eintrag in der Liste
    /// (auch fehlgeschlagene) bleiben unberührt – sonst würde eine kaputte Datei bei jedem Scan neu versucht.</param>
    public Task ScanFolders(bool periodic = false) => Task.Run(async () =>
    {
        if (!periodic) Log.Info(Log.Watcher, "Scan der überwachten Ordner gestartet");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int files = 0, known = 0, probed = 0;
        var added = new List<Job>();
        // 1. Sofort einreihen (erscheint gleich in der Warteschlange) – nur aus der Datenbank bekannte Dateien nicht.
        foreach (var folder in Folders().Where(f => Directory.Exists(f.Path)))
            foreach (var f in Directory.EnumerateFiles(folder.Path, "*",
                         folder.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
            {
                if (f.Contains(Encoder.TmpMarker, StringComparison.OrdinalIgnoreCase) || _settings.ProfileFor(f) is not { } profile) continue;
                files++;
                if (profile.ParsedTag() is { } tag && KnownFiles.IsTagged(f, tag)) { known++; continue; }
                if (new FileInfo(f).Length < _settings.MinSizeMb * 1024 * 1024) continue; // würde nur übersprungen
                if (periodic) lock (_jobs) if (_jobs.Any(j => string.Equals(j.Input, f, StringComparison.OrdinalIgnoreCase))) continue;
                if (AddFile(f, Scan) is { } job) added.Add(job);
            }

        // 2. Tags parallel vorab prüfen, während die Warteschlange schon läuft. Jede Datei wird genau einmal geprüft:
        //    getaggt → still aus der Liste; nicht getaggt → der Encoder nutzt dasselbe Ergebnis.
        await Parallel.ForEachAsync(added, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (job, _) =>
        {
            if (_settings.ProfileFor(job.Input)?.ParsedTag() is not { } tag) return; // auch schon erledigte: Ergebnis liegt vor, kein neuer Aufruf
            try { if (!await job.TagProbe(() => Encoder.HasTag(_settings, job.Input, tag))) return; }
            catch (Exception) { return; } // gesperrt, unlesbar … → der Encoder meldet es
            job.TryClaim(); // hat der Encoder den Job schon, überspringt er ihn mit demselben Ergebnis
            Interlocked.Increment(ref probed);
            Remove(job); // bereits komprimiert: nicht in der Liste stehen lassen
        });
        if (periodic && added.Count == probed) return;
        Log.Info(Log.Watcher, $"Scan beendet in {sw.Elapsed.TotalSeconds:0.0} s: {files} Videodateien, " +
            $"{known + probed} bereits komprimiert ({known} aus der Datenbank), {added.Count - probed} zu komprimieren");
    });

    List<WatchFolder> Folders() { lock (_settings.Sync) return [.. _settings.Folders]; }

    async Task Loop()
    {
        await foreach (var job in _channel.Reader.ReadAllAsync())
        {
            while (_paused) await Task.Delay(500);
            if (job.IsFinished || !job.TryClaim()) continue; // abgebrochen oder vom Scan als „schon komprimiert“ entfernt
            Log.CurrentUser.Value = job.User; // Protokoll dieses Jobs dem auslösenden Benutzer zuordnen

            var profile = _settings.ProfileFor(job.Input);
            if (profile is null) { job.Finish(JobState.Skipped, "Übersprungen: kein Profil"); continue; }

            job.State = JobState.Running;
            job.Detail = profile.Name;
            try
            {
                await Encoder.Run(job, profile, _settings, p => { lock (_produced) _produced.Add(p); });
            }
            catch (OperationCanceledException) { job.Finish(JobState.Canceled, "Abgebrochen"); }
            catch (Exception ex) { job.Finish(JobState.Failed, "Fehler: " + ex.Message); }
        }
    }
}
