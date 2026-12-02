using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Channels;
using System.Windows.Threading;

namespace AutoComp;

/// <summary>Warteschlange (ein Job gleichzeitig) + Überwachung der Eingangsordner.</summary>
public class JobQueue
{
    public ObservableCollection<Job> Jobs { get; } = [];
    public bool Paused { get; set; }

    readonly Settings _settings;
    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    readonly Channel<Job> _channel = Channel.CreateUnbounded<Job>();
    readonly List<FileSystemWatcher> _watchers = [];
    // Von uns erzeugte Dateien – sonst würde die Überwachung sie erneut komprimieren.
    readonly HashSet<string> _produced = new(StringComparer.OrdinalIgnoreCase);

    public JobQueue(Settings settings)
    {
        _settings = settings;
        _ = Task.Run(Loop);
    }

    /// <summary>Datei oder Ordner (rekursiv) einreihen; Dateien ohne passendes Profil werden ignoriert.</summary>
    public void Add(string path)
    {
        if (Directory.Exists(path))
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) Add(f);
            return;
        }
        if (path.Contains(Encoder.TmpMarker, StringComparison.OrdinalIgnoreCase) || _settings.ProfileFor(path) is null) return;
        lock (_produced) if (_produced.Contains(path)) return;

        _ui.Invoke(() =>
        {
            if (Jobs.Any(j => !j.IsFinished && string.Equals(j.Input, path, StringComparison.OrdinalIgnoreCase))) return;
            var job = new Job(path);
            Jobs.Add(job);
            _channel.Writer.TryWrite(job);
        });
    }

    public void Cancel(Job job)
    {
        job.Cts.Cancel();
        if (job.State == JobState.Waiting) job.Finish(JobState.Canceled, "Abgebrochen");
    }

    public void ClearFinished()
    {
        foreach (var j in Jobs.Where(j => j.IsFinished).ToList()) Jobs.Remove(j);
    }

    public void RestartWatchers()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        foreach (var folder in _settings.Folders.Where(f => Directory.Exists(f.Path)))
        {
            var w = new FileSystemWatcher(folder.Path)
            {
                IncludeSubdirectories = folder.Recursive,
                NotifyFilter = NotifyFilters.FileName,
                InternalBufferSize = 64 * 1024,
            };
            w.Created += (_, e) => Add(e.FullPath);
            w.Renamed += (_, e) => Add(e.FullPath);
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
        }
    }

    /// <summary>Bereits vorhandene Dateien in den überwachten Ordnern einreihen (bereits getaggte werden übersprungen).</summary>
    public Task ScanFolders() => Task.Run(() =>
    {
        foreach (var folder in _settings.Folders.Where(f => Directory.Exists(f.Path)).ToList())
            foreach (var f in Directory.EnumerateFiles(folder.Path, "*",
                         folder.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
                Add(f);
    });

    async Task Loop()
    {
        await foreach (var job in _channel.Reader.ReadAllAsync())
        {
            while (Paused) await Task.Delay(500);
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
