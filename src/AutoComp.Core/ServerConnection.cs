using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoComp.Server;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace AutoComp.Client;

/// <summary>Verbindungsdaten des Clients: client.json im Datenordner (Token unter Windows per DPAPI nur für dieses Konto lesbar).</summary>
public class ClientConfig
{
    /// <summary>host oder host:port.</summary>
    public string Address { get; set; } = "";
    /// <summary>SHA-256 des Server-Zertifikats, beim ersten Verbinden bestätigt.</summary>
    public string Fingerprint { get; set; } = "";
    public string UserName { get; set; } = "";
    public string? ProtectedToken { get; set; }
    public AppTheme Theme { get; set; }

    [JsonIgnore]
    public string? Token
    {
        get
        {
            try { return ProtectedToken is null ? null : Encoding.UTF8.GetString(Unprotect(Convert.FromBase64String(ProtectedToken))); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
        }
        set => ProtectedToken = value is null ? null : Convert.ToBase64String(Protect(Encoding.UTF8.GetBytes(value)));
    }

    // ponytail: auf dem Mac nur Dateirechte 600 statt Schlüsselbund – reicht für ein LAN-Token, Schlüsselbund bei Bedarf.
    static byte[] Protect(byte[] b) => OperatingSystem.IsWindows() ? ProtectedData.Protect(b, null, DataProtectionScope.CurrentUser) : b;
    static byte[] Unprotect(byte[] b) => OperatingSystem.IsWindows() ? ProtectedData.Unprotect(b, null, DataProtectionScope.CurrentUser) : b;

    [JsonIgnore] public Uri BaseUri => new($"https://{(Address.Contains(':') ? Address : $"{Address}:{Protocol.DefaultPort}")}/");

    /// <summary>Server auf diesem PC – Client und Server teilen sich den Programmordner (Updates nur über den Server).</summary>
    [JsonIgnore]
    public bool IsLocal => BaseUri.IsLoopback || BaseUri.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    static string FilePath => Path.Combine(Db.Dir, "client.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static ClientConfig Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Db.Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}

/// <summary>Verbindung zum Server und clientseitige Abbilder (Jobs, Einstellungen, Protokoll) – alles auf dem UI-Thread aktualisiert
/// (dem Thread, auf dem die Verbindung erzeugt wurde; WPF und Avalonia setzen dort einen SynchronizationContext).</summary>
public sealed class ServerConnection
{
    public const int MaxLogEntries = 20_000;

    public ClientConfig Config { get; }
    public HubConnection Hub { get; }
    public ObservableCollection<Job> Jobs { get; } = [];
    public ObservableCollection<LogEntry> LogEntries { get; } = [];
    /// <summary>Bearbeitbare Kopie; <see cref="SaveSettings"/> schickt sie an den Server.</summary>
    public Settings Settings { get; private set; } = new();
    public UserInfo? Me { get; private set; }
    public ServerInfo? Info { get; private set; }
    public string DataPath { get; private set; } = "";
    public bool Paused { get; private set; }
    public bool IsAdmin => Me?.Role == Roles.Admin;
    public bool IsConnected => Hub.State == HubConnectionState.Connected;

    /// <summary>Alle auf dem UI-Thread.</summary>
    public event Action? Loaded, SettingsReplaced, StatsChanged, PausedChanged, ConnectionChanged;
    public event Action<string>? ToolsProgress, ServerUpdating;

    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new SynchronizationContext();
    string _serverJson = "";

    public ServerConnection(ClientConfig config)
    {
        Config = config;
        Hub = new HubConnectionBuilder()
            .WithUrl(new Uri(config.BaseUri, Protocol.HubPath.TrimStart('/')), o =>
            {
                o.AccessTokenProvider = () => Task.FromResult(config.Token);
                o.HttpMessageHandlerFactory = h =>
                {
                    if (h is HttpClientHandler hh) hh.ServerCertificateCustomValidationCallback = (_, cert, _, _) => Matches(cert, config.Fingerprint);
                    return h;
                };
                o.WebSocketConfiguration = ws => ws.RemoteCertificateValidationCallback = (_, cert, _, _) => Matches(cert, config.Fingerprint);
            })
            .WithAutomaticReconnect(new Forever())
            .Build();

        On<JobDto>(Protocol.JobChanged, Apply);
        On<Guid>(Protocol.JobRemoved, id => { if (Jobs.FirstOrDefault(j => j.Id == id) is { } j) Jobs.Remove(j); });
        On<bool>(Protocol.PausedChanged, p => { Paused = p; PausedChanged?.Invoke(); });
        On<LogEntry>(Protocol.LogWritten, e =>
        {
            LogEntries.Insert(0, e);
            if (LogEntries.Count > MaxLogEntries) LogEntries.RemoveAt(LogEntries.Count - 1);
        });
        On<string>(Protocol.SettingsChanged, json =>
        {
            // Ungespeicherte eigene Änderungen nicht überschreiben – Speichern meldet dann den Konflikt.
            if (Settings.ToJson() == _serverJson) ReplaceSettings(json);
        });
        Hub.On(Protocol.StatsChanged, () => _ui.Post(_ => StatsChanged?.Invoke(), null));
        On<string>(Protocol.ToolsProgress, s => ToolsProgress?.Invoke(s));
        On<string>(Protocol.ServerUpdating, v => ServerUpdating?.Invoke(v));

        Hub.Reconnecting += _ => Changed();
        Hub.Closed += _ => Changed();
        Hub.Reconnected += async _ =>
        {
            await Changed();
            try { await Load(); }
            catch (Exception) { /* ponytail: Anzeige bleibt auf altem Stand bis zur nächsten Verbindung; selten (Server startet gerade neu) */ }
        };
    }

    void On<T>(string method, Action<T> handler) => Hub.On<T>(method, x => _ui.Post(_ => handler(x), null));
    Task Changed() => OnUi(() => ConnectionChanged?.Invoke());

    Task OnUi(Action action)
    {
        var done = new TaskCompletionSource();
        _ui.Post(_ =>
        {
            try { action(); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
        }, null);
        return done.Task;
    }

    sealed class Forever : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext c) => TimeSpan.FromSeconds(c.PreviousRetryCount == 0 ? 0 : 5);
    }

    /// <summary>Verbinden und Zustand laden. 401 → <see cref="UnauthorizedAccessException"/> (neu anmelden).</summary>
    public async Task Connect()
    {
        try { await Hub.StartAsync(); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new UnauthorizedAccessException("Anmeldung abgelaufen – bitte neu anmelden.", ex);
        }
        await Changed();
        await Load();
    }

    async Task Load()
    {
        var state = await Hub.InvokeAsync<StateDto>("GetState");
        var log = await Hub.InvokeAsync<List<LogEntry>>("GetLog", DateTime.Today.AddDays(-Log.RetentionDays));
        await OnUi(() =>
        {
            Info = state.Server;
            Me = state.Me;
            DataPath = state.DataPath;
            Paused = state.Paused;
            Jobs.Clear();
            foreach (var j in state.Jobs) Apply(j);
            LogEntries.Clear();
            foreach (var e in log) LogEntries.Add(e);
            ReplaceSettings(state.Settings);
            Loaded?.Invoke();
            PausedChanged?.Invoke();
        });
    }

    void Apply(JobDto d)
    {
        var job = Jobs.FirstOrDefault(j => j.Id == d.Id);
        if (job is null) Jobs.Add(job = new Job(d.Input) { Id = d.Id, User = d.User });
        job.State = d.State;
        job.Status = d.Status;
        job.Progress = d.Progress;
        job.Detail = d.Detail;
    }

    void ReplaceSettings(string json)
    {
        Settings = Settings.FromJson(json);
        _serverJson = Settings.ToJson();
        SettingsReplaced?.Invoke();
    }

    /// <summary>Speichert, falls geändert. Konflikt/Fehler → Meldung zurück, der aktuelle Server-Stand wird geladen.</summary>
    public async Task<string?> SaveSettings()
    {
        // Nacheinander: ein zweites Speichern (z.B. schneller Seitenwechsel) schickte sonst noch die alte Revision
        // und liefe in einen Konflikt mit dem eigenen ersten.
        await _saving.WaitAsync();
        try
        {
            var json = Settings.ToJson();
            if (json == _serverJson || !IsConnected) return null;
            var revision = await Hub.InvokeAsync<int>("SaveSettings", json);
            Settings.Revision = revision;
            // Gespeichert ist der gesendete Stand – Änderungen während des Wartens bleiben ungespeichert und gehen beim nächsten Mal mit.
            var sent = Settings.FromJson(json);
            sent.Revision = revision;
            _serverJson = sent.ToJson();
            return null;
        }
        catch (HubException ex)
        {
            ReplaceSettings((await Hub.InvokeAsync<StateDto>("GetState")).Settings);
            return Clean(ex);
        }
        finally { _saving.Release(); }
    }

    readonly SemaphoreSlim _saving = new(1, 1);

    /// <summary>„An unexpected error occurred invoking 'X' on the server. HubException: Text“ → „Text“.</summary>
    public static string Clean(Exception ex)
    {
        var m = ex.Message;
        var i = m.IndexOf("HubException: ", StringComparison.Ordinal);
        return i >= 0 ? m[(i + 14)..] : m;
    }

    // ---------- Vor der Verbindung: Server prüfen, anmelden ----------

    static bool Matches(X509Certificate? cert, string fingerprint) =>
        cert is not null && Protocol.Fingerprint(cert).Equals(fingerprint, StringComparison.OrdinalIgnoreCase);

    /// <summary>Fragt den Server ab und liefert seinen Fingerabdruck – noch ohne ihm zu vertrauen (es wird nichts Geheimes gesendet).</summary>
    public static async Task<(ServerInfo Info, string Fingerprint)> Probe(ClientConfig config)
    {
        string? seen = null;
        using var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => { seen = cert is null ? null : Protocol.Fingerprint(cert); return cert is not null; },
        }) { Timeout = TimeSpan.FromSeconds(10) };
        var info = await http.GetFromJsonAsync<ServerInfo>(new Uri(config.BaseUri, "api/info"))
                   ?? throw new InvalidDataException("Keine Antwort vom Server.");
        return (info, seen!);
    }

    /// <summary>Meldet sich mit dem gepinnten Fingerabdruck an; Token landet in der Konfiguration.</summary>
    public static async Task Login(ClientConfig config, string name, string password)
    {
        using var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => Matches(cert, config.Fingerprint),
        }) { Timeout = TimeSpan.FromSeconds(30) };
        var resp = await http.PostAsJsonAsync(new Uri(config.BaseUri, "api/login"), new LoginRequest(name, password));
        var r = await resp.Content.ReadFromJsonAsync<LoginResponse>();
        if (r?.Token is null) throw new UnauthorizedAccessException(r?.Error ?? $"Anmeldung fehlgeschlagen ({(int)resp.StatusCode}).");
        config.UserName = name.Trim();
        config.Token = r.Token;
    }
}
