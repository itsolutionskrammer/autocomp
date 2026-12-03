using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Sources;

namespace AutoComp.Server;

/// <summary><c>AutoComp.exe --server</c>: ohne Fenster, Kestrel (HTTPS) + SignalR, eine Warteschlange für alle Clients.</summary>
public static class ServerHost
{
    public static string Version => typeof(ServerHost).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// <summary>Einstieg für <c>--server</c>; blockiert bis zum Ende.</summary>
    public static int Run()
    {
        // Global\: der Dienst läuft in Sitzung 0 – ein lokaler Name würde einen zweiten Server in Sitzung 1 nicht verhindern.
        using var mutex = new Mutex(true, @"Global\AutoComp.Server", out var first);
        if (!first) return 0;

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error(Log.App, "Absturz: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => Log.Error(Log.App, "Unbeobachteter Fehler: " + e.Exception);
        Db.Open();
        Log.Init();
        Log.Info(Log.App, $"AutoComp-Server {Version} gestartet (Konto {Environment.UserDomainName}\\{Environment.UserName}, Port {Protocol.DefaultPort}"
                               + (WindowsServiceHelpers.IsWindowsService() ? ", Windows-Dienst)" : ")"));
        try
        {
            var (app, state) = Build(Protocol.DefaultPort);
            state.StartBackgroundWork(checkUpdates: true);
            app.Run();
        }
        catch (Exception ex)
        {
            Log.Error(Log.App, "Server beendet mit Fehler: " + ex);
            return 1;
        }
        finally
        {
            Log.Info(Log.App, "AutoComp-Server beendet");
            Db.Close();
        }
        return 0;
    }

    /// <summary>Baut den Server auf (Datenbank muss offen sein). Auch für Integrationstests.</summary>
    public static (WebApplication App, ServerState State) Build(int port)
    {
        var cert = LoadOrCreateCertificate();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddWindowsService(o => o.ServiceName = ServerSetup.ServiceName); // wirkt nur, wenn Windows uns als Dienst startet
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(port, l => l.UseHttps(cert)));
        builder.Services.AddSignalR(o =>
        {
            o.AddFilter<AuthFilter>();
            o.MaximumReceiveMessageSize = 16 * 1024 * 1024; // importierte Preset-Dateien
        });
        var state = new ServerState(Settings.Load(out _), cert);
        builder.Services.AddSingleton(state);

        var app = builder.Build();
        state.Hub = app.Services.GetRequiredService<IHubContext<AutoCompHub>>();

        app.MapGet("/api/info", () => state.Info);
        app.MapPost("/api/login", (LoginRequest r) =>
        {
            try
            {
                return Users.Login(r.Name, r.Password) is { } token
                    ? Results.Ok(new LoginResponse(token, null))
                    : Results.Json(new LoginResponse(null, "Name oder Passwort falsch."), statusCode: 401);
            }
            catch (InvalidOperationException ex) { return Results.Json(new LoginResponse(null, ex.Message), statusCode: 429); }
        });
        // Hub nur mit gültigem Token (Header oder – bei WebSockets – Query-String, so schickt es der SignalR-Client).
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments(Protocol.HubPath))
            {
                var auth = ctx.Request.Headers.Authorization.ToString();
                var token = auth.StartsWith("Bearer ") ? auth[7..] : ctx.Request.Query["access_token"].ToString();
                if (token.Length == 0 || Users.Validate(token) is null) { ctx.Response.StatusCode = 401; return; }
                ctx.Items["token"] = token;
            }
            await next();
        });
        app.MapHub<AutoCompHub>(Protocol.HubPath);
        return (app, state);
    }

    /// <summary>Selbstsigniert, beim ersten Start erzeugt. Clients pinnen den Fingerabdruck (SHA-256) – ein CA-Zertifikat braucht es im LAN nicht.</summary>
    static X509Certificate2 LoadOrCreateCertificate()
    {
        var file = Path.Combine(Db.Dir, "server.pfx"); // DPAPI-geschützt: nur dieses Windows-Konto kann den Schlüssel lesen
        if (File.Exists(file))
            try { return X509CertificateLoader.LoadPkcs12(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser), null); }
            catch (CryptographicException ex)
            {
                Log.Warn(Log.App, $"Server-Zertifikat unlesbar ({ex.Message}) – erzeuge ein neues. Clients müssen den neuen Fingerabdruck bestätigen.");
            }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN=AutoComp-Server {Environment.MachineName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(30));
        var pfx = cert.Export(X509ContentType.Pfx);
        File.WriteAllBytes(file, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
        var loaded = X509CertificateLoader.LoadPkcs12(pfx, null);
        Log.Info(Log.App, "Server-Zertifikat erzeugt, Fingerabdruck " + Protocol.Fingerprint(loaded));
        return loaded;
    }

}

/// <summary>Gemeinsamer Zustand des Servers: Einstellungen, Warteschlange, Weitergabe von Ereignissen an alle Clients.</summary>
public sealed class ServerState
{
    public Settings Settings { get; }
    public JobQueue Queue { get; }
    public ServerInfo Info { get; } = new(Environment.MachineName, ServerHost.Version, Protocol.Version);
    public string Fingerprint { get; }
    public IHubContext<AutoCompHub>? Hub { get; set; }

    readonly ConcurrentDictionary<Guid, Job> _dirty = new();
    // Erst bei Bedarf: braucht VelopackApp.Run() – im Testprozess gibt es das nicht.
    readonly Lazy<UpdateManager> _lazyUpdates = new(() => new UpdateManager(new GithubSource(Protocol.RepoUrl, null, false)));
    UpdateManager _updates => _lazyUpdates.Value;
    string _lastEditor = "einem anderen Benutzer";
    int _downloading;

    public ServerState(Settings settings, X509Certificate cert)
    {
        Settings = settings;
        Fingerprint = Protocol.Fingerprint(cert);
        Queue = new JobQueue(settings);
        Queue.JobAdded += j =>
        {
            j.PropertyChanged += (_, _) => _dirty[j.Id] = j;
            _dirty[j.Id] = j;
        };
        Queue.JobRemoved += j =>
        {
            _dirty.TryRemove(j.Id, out _);
            Send(Protocol.JobRemoved, j.Id);
        };
        Queue.PausedChanged += () => Send(Protocol.PausedChanged, Queue.Paused);
        Log.Written += e => Send(Protocol.LogWritten, e);
        Stats.Changed += () => Send(Protocol.StatsChanged);
        _ = FlushJobs();
    }

    /// <summary>An alle Clients; darf nie werfen – läuft u.a. innerhalb von Log.Write.</summary>
    void Send(string method, params object?[] args)
    {
        try { Hub?.Clients.All.SendCoreAsync(method, args).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); }
        catch (Exception) { /* z.B. Server fährt herunter – Ereignis verwerfen */ }
    }

    /// <summary>Job-Änderungen gesammelt alle 250 ms senden – Fortschritt kommt sonst dutzendfach pro Sekunde.</summary>
    async Task FlushJobs()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync())
            foreach (var id in _dirty.Keys)
                if (_dirty.TryRemove(id, out var job) && Queue.Find(id) is not null)
                    Send(Protocol.JobChanged, JobDto.From(job));
    }

    public void StartBackgroundWork(bool checkUpdates)
    {
        Queue.RestartWatchers();
        _ = Queue.ScanFolders(); // während der Server aus war, kann die Überwachung nichts bemerkt haben
        if (!File.Exists(Settings.HandBrakePath) || !File.Exists(Settings.FfmpegPath))
        {
            Log.Info(Log.Tools, "Werkzeuge fehlen – werden automatisch heruntergeladen");
            _ = DownloadTools().ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted); // Fehler ist schon protokolliert
        }
        _ = Gpu.Detect(Settings.FfmpegPath); // protokolliert, was die Grafikkarte kann
        if (checkUpdates && _updates.IsInstalled) _ = UpdateLoop();
    }

    // ---------- Einstellungen ----------

    public string SettingsJson() { lock (Settings.Sync) return Settings.ToJson(); }

    /// <summary>Übernimmt den Stand eines Clients. Optimistische Sperre: er muss auf der aktuellen Revision beruhen.</summary>
    public int SaveSettings(string json, UserInfo user)
    {
        var incoming = Settings.FromJson(json);
        lock (Settings.Sync)
        {
            if (incoming.Revision != Settings.Revision)
                throw new HubException($"Die Einstellungen wurden inzwischen von {_lastEditor} geändert. Deine Änderungen wurden verworfen, der aktuelle Stand wird geladen.");
            // Werkzeugpfade sind ausführbare Programme auf dem Server – nur Administratoren.
            if (user.Role != Roles.Admin && (incoming.HandBrakePath != Settings.HandBrakePath || incoming.FfmpegPath != Settings.FfmpegPath))
                throw new HubException("Werkzeugpfade darf nur ein Administrator ändern.");
            Settings.CopyFrom(incoming);
            return Commit(user.Name);
        }
    }

    /// <summary>Speichert, startet die Überwachung neu und verteilt den neuen Stand an alle Clients.</summary>
    public int Commit(string? editor)
    {
        lock (Settings.Sync)
        {
            if (!Settings.Save()) return Settings.Revision;
            _lastEditor = editor ?? "dem Server";
            Queue.RestartWatchers();
            Send(Protocol.SettingsChanged, Settings.ToJson());
            return Settings.Revision;
        }
    }

    public async Task DownloadTools()
    {
        if (Interlocked.Exchange(ref _downloading, 1) == 1) throw new InvalidOperationException("Der Download läuft bereits.");
        try
        {
            var target = new Settings(); // nimmt die Pfade auf; übernommen wird erst nach vollständigem Download
            await Tools.DownloadAll(target, new Reporter(s => Send(Protocol.ToolsProgress, s)));
            lock (Settings.Sync)
            {
                Settings.HandBrakePath = target.HandBrakePath;
                Settings.FfmpegPath = target.FfmpegPath;
                Commit(Log.CurrentUser.Value);
            }
            Send(Protocol.ToolsProgress, "✓ HandBrakeCLI und ffmpeg sind installiert.");
        }
        catch (Exception ex)
        {
            Send(Protocol.ToolsProgress, "Fehler: " + ex.Message);
            throw;
        }
        finally { _downloading = 0; }
    }

    sealed class Reporter(Action<string> a) : IProgress<string> { public void Report(string v) => a(v); }

    // ---------- Updates ----------

    /// <summary>Alle 6 h prüfen; installiert nur, wenn gerade nichts komprimiert wird.</summary>
    async Task UpdateLoop()
    {
        await Task.Delay(TimeSpan.FromMinutes(1));
        while (true)
        {
            try
            {
                if (await _updates.CheckForUpdatesAsync() is { } u)
                {
                    if (Queue.Jobs.Any(j => j.State == JobState.Running))
                        Log.Info(Log.Update, $"Update auf {u.TargetFullRelease.Version} verfügbar – wird installiert, sobald keine Komprimierung läuft");
                    else await ApplyUpdate(u);
                }
            }
            catch (Exception ex) { Log.Warn(Log.Update, "Update-Prüfung fehlgeschlagen: " + ex.Message); }
            await Task.Delay(Queue.Jobs.Any(j => j.State == JobState.Running) ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(6));
        }
    }

    /// <summary>Neuere Version oder null; null auch, wenn nicht installiert (Entwicklung).</summary>
    public async Task<UpdateInfo?> CheckUpdate() => _updates.IsInstalled ? await _updates.CheckForUpdatesAsync() : null;

    public async Task ApplyUpdate(UpdateInfo u)
    {
        var v = u.TargetFullRelease.Version.ToString();
        Log.Info(Log.Update, $"Lade Server-Update {v}");
        await _updates.DownloadUpdatesAsync(u);
        Send(Protocol.ServerUpdating, v);
        foreach (var j in Queue.Jobs) j.Cts.Cancel();
        Log.Info(Log.Update, $"Installiere Version {v} und starte den Server neu");
        await Task.Delay(1000); // Abbruch protokollieren, Clients benachrichtigen
        // Beendet auch einen Client, der aus demselben Programmordner läuft (Host) – der wird mit aktualisiert.
        if (!WindowsServiceHelpers.IsWindowsService()) { _updates.ApplyUpdatesAndRestart(u, ["--server"]); return; }
        // Dienst: Windows soll ihn neu starten, nicht Velopack (sonst liefe er als normaler Prozess außerhalb des Dienstes).
        // Ende ohne Abmeldung beim Dienst-Manager zählt als Absturz → die Wiederherstellung startet nach 30 s die neue Version.
        _updates.WaitExitThenApplyUpdates(u, silent: true, restart: false);
        Db.Close();
        Process.GetCurrentProcess().Kill();
    }
}

/// <summary>Prüft bei jedem Hub-Aufruf das Token (gelöschte Benutzer/geänderte Passwörter wirken sofort) und merkt sich den Aufrufer fürs Protokoll.</summary>
sealed class AuthFilter : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext ctx, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var token = ctx.Context.GetHttpContext()?.Items["token"] as string ?? "";
        var user = Users.Validate(token) ?? throw new HubException("Anmeldung abgelaufen – bitte neu anmelden.");
        ctx.Context.Items["user"] = user;
        Log.CurrentUser.Value = user.Name;
        try { return await next(ctx); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
                                       or System.Text.Json.JsonException or InvalidDataException or ArgumentException)
        {
            throw new HubException(ex.Message); // verständliche Meldung an den Client statt „An unexpected error occurred“
        }
        catch (Exception ex) when (ex is not HubException)
        {
            Log.Error(Log.App, $"Fehler bei {ctx.HubMethodName}: {ex}");
            throw new HubException("Interner Fehler auf dem Server – Details im Protokoll.");
        }
    }
}
