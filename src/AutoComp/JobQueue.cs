using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Channels;
using System.Windows.Threading;

namespace AutoComp;

/// <summary>Warteschlange (ein Job gleichzeitig) + Überwachung der Eingangsordner.</summary>
public class JobQueue
{
    public const string Manual = "manuell", Watched = "Überwachung", Scan = "Scan";

    public ObservableCollection<Job> Jobs { get; } = [];

    public bool Paused
    {
        get => _paused;
        set { _paused = value; Log.Info(Log.Queue, value ? "Warteschlange pausiert" : "Warteschlange fortgesetzt"); }
    }

    readonly Settings _settings;
    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    readonly Channel<Job> _channel = Channel.CreateUnbounded<Job>();
    readonly List<FileSystemWatcher> _watchers = [];
    // Von uns erzeugte Dateien – sonst würde die Überwachung sie erneut komprimieren.
    readonly HashSet<string> _produced = new(StringComparer.OrdinalIgnoreCase);
    string? _watchSignature;
    bool _paused;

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
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) Add(f, source);
            return;
        }
        if (path.Contains(Encoder.TmpMarker, StringComparison.OrdinalIgnoreCase)) return; // eigene Zwischendateien, nicht loggen
        if (_settings.ProfileFor(path) is null)
        {
            Log.Detail(Log.Queue, $"Ignoriert ({source}): kein Profil für diesen Container", path);
            return;
        }
        lock (_produced)
            if (_produced.Contains(path))
            {
                Log.Detail(Log.Queue, "Ignoriert: von AutoComp erzeugte Datei", path);
                return;
            }

        _ui.Invoke(() =>
        {
            if (Jobs.Any(j => !j.IsFinished && string.Equals(j.Input, path, StringComparison.OrdinalIgnoreCase)))
            {
                Log.Detail(Log.Queue, "Bereits in der Warteschlange", path);
                return;
            }
            var job = new Job(path);
            Jobs.Add(job);
            _channel.Writer.TryWrite(job);
            Log.Info(Log.Queue, $"Hinzugefügt ({source})", path);
        });
    }

    public void Cancel(Job job)
    {
        Log.Info(Log.Queue, "Abbruch angefordert", job.Input);
        job.Cts.Cancel();
        if (job.State == JobState.Waiting) job.Finish(JobState.Canceled, "Abgebrochen");
    }

    public void ClearFinished()
    {
        var done = Jobs.Where(j => j.IsFinished).ToList();
        foreach (var j in done) Jobs.Remove(j);
        Log.Detail(Log.Queue, $"{done.Count} erledigte Einträge aus der Liste entfernt");
    }

    public void RestartWatchers()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();

        var signature = string.Join("|", _settings.Folders.Select(f => $"{f.Path}:{f.Recursive}:{Directory.Exists(f.Path)}"));
        var changed = signature != _watchSignature; // nur bei Änderung loggen – wird bei jedem Seitenwechsel aufgerufen
        _watchSignature = signature;

        foreach (var folder in _settings.Folders)
        {
            if (!Directory.Exists(folder.Path))
            {
                if (changed) Log.Warn(Log.Watcher, $"Ordner nicht gefunden, wird nicht überwacht: {folder.Path}");
                continue;
            }
            var w = new FileSystemWatcher(folder.Path)
            {
                IncludeSubdirectories = folder.Recursive,
                NotifyFilter = NotifyFilters.FileName,
                InternalBufferSize = 64 * 1024,
            };
            w.Created += (_, e) => Add(e.FullPath, Watched);
            w.Renamed += (_, e) => Add(e.FullPath, Watched);
            w.Error += (_, e) => Log.Error(Log.Watcher,
                $"Überwachung von {folder.Path} gestört: {e.GetException().Message} – ggf. „Ordner jetzt scannen“ ausführen.");
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
        }
        if (changed)
            Log.Info(Log.Watcher, _watchers.Count == 0
                ? "Keine Ordner überwacht"
                : "Überwache: " + string.Join(", ", _watchers.Select(w => w.Path + (w.IncludeSubdirectories ? " (mit Unterordnern)" : ""))));
    }

    /// <summary>Bereits vorhandene Dateien in den überwachten Ordnern einreihen (bereits getaggte werden übersprungen).</summary>
    public Task ScanFolders() => Task.Run(async () =>
    {
        Log.Info(Log.Watcher, "Scan der überwachten Ordner gestartet");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var files = _settings.Folders.Where(f => Directory.Exists(f.Path)).ToList()
            .SelectMany(folder => Directory.EnumerateFiles(folder.Path, "*",
                folder.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
            .Where(f => !f.Contains(Encoder.TmpMarker, StringComparison.OrdinalIgnoreCase) && _settings.ProfileFor(f) is not null)
            .ToList();

        // Bereits komprimierte Dateien gar nicht erst einreihen: erst Datenbank, sonst ffprobe – parallel.
        int known = 0, probed = 0;
        var todo = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (f, _) =>
        {
            if (_settings.ProfileFor(f)?.ParsedTag() is { } tag)
                try
                {
                    if (KnownFiles.IsTagged(f, tag)) { Interlocked.Increment(ref known); return; }
                    if (await Encoder.HasTag(_settings, f, tag)) { KnownFiles.Remember(f, tag); Interlocked.Increment(ref probed); return; }
                }
                catch (Exception) { /* gesperrt, unlesbar, ffprobe fehlt … → die Warteschlange prüft und meldet es */ }
            todo.Add(f);
        });
        foreach (var f in todo.Order()) Add(f, Scan);
        Log.Info(Log.Watcher, $"Scan beendet in {sw.Elapsed.TotalSeconds:0.0} s: {files.Count} Videodateien, " +
            $"{known + probed} bereits komprimiert ({known} aus der Datenbank), {todo.Count} eingereiht");
    });

    async Task Loop()
    {
        await foreach (var job in _channel.Reader.ReadAllAsync())
        {
            while (_paused) await Task.Delay(500);
            if (job.IsFinished) continue; // während des Wartens abgebrochen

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
