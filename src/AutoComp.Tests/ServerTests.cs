using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using AutoComp.Client;
using AutoComp.Server;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace AutoComp.Tests;

/// <summary>Db ist statisch – alle Tests, die sie öffnen, laufen nacheinander.</summary>
[CollectionDefinition("Db")]
public class DbCollection;

[Collection("Db")]
public class ServerTests
{
    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "autocomp-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Users_LoginTokensLockoutAndLastAdmin()
    {
        var dir = TempDir();
        try
        {
            Db.Open(Path.Combine(dir, "autocomp.db"));
            Users.Create("Admin", "geheim123", Roles.Admin);
            Assert.Throws<InvalidOperationException>(() => Users.Create("admin", "anders123", Roles.User)); // Name ohne Groß/klein
            Assert.Throws<InvalidOperationException>(() => Users.Create("kurz", "1234567", Roles.User));

            Assert.Null(await Users.Login("admin", "falsch"));
            var token = (await Users.Login(" admin ", "geheim123"))!;
            Assert.Equal("Admin", Users.Validate(token)!.Name);
            Assert.Null(Users.Validate(token + "x"));

            // Passwort ändern beendet alle Anmeldungen
            var id = Users.List().Single().Id;
            Users.Update(id, "neuesPasswort", Roles.Admin);
            Assert.Null(Users.Validate(token));

            // Letzter Administrator bleibt
            Assert.Throws<InvalidOperationException>(() => Users.Update(id, null, Roles.User));
            Assert.Throws<InvalidOperationException>(() => Users.Delete(id));

            // Sperre nach 5 Fehlversuchen – auch das richtige Passwort wird dann abgewiesen
            Users.Create("bob", "richtig123", Roles.User);
            for (var i = 0; i < 5; i++) Assert.Null(await Users.Login("bob", "falsch"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Users.Login("bob", "richtig123"));
        }
        finally
        {
            Db.Close();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Db_MigratesV2ToV3_KeepsDataAndBacksUp()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "autocomp.db");
        try
        {
            // Stand von 1.0.9 nachbauen: Schema v2 mit einem Protokolleintrag
            Db.Open(path);
            Db.Use(c => Db.Cmd(c, """
                DROP TABLE users; DROP TABLE sessions; DROP TABLE directory; ALTER TABLE log DROP COLUMN user; PRAGMA user_version = 2;
                INSERT INTO log (time, level, area, message) VALUES ('2026-11-30 10:00:00.000', 1, 'App', 'alt');
                """).ExecuteNonQuery());
            Db.Close();

            Db.Open(path);
            Assert.True(File.Exists(path + ".vor-schema-3.bak"));
            var e = Assert.Single(Log.Query(DateTime.MinValue, 10));
            Assert.Equal("alt", e.Message);
            Assert.Null(e.User);
            Assert.False(Users.Any());
        }
        finally
        {
            Db.Close();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Settings_CopyFromKeepsObjectsAndLogsFieldChanges()
    {
        var server = new Settings();
        server.Profiles.Add(new Profile { Name = "A", Extensions = "mkv" });
        server.Changes();
        var original = server.Profiles[0];

        var client = Settings.FromJson(server.ToJson());
        client.Profiles[0].Args = "-crf 30";
        client.Profiles.Add(new Profile { Name = "B" });
        client.MinSizeMb = 3;

        server.CopyFrom(client);
        Assert.Same(original, server.Profiles[0]); // gleiches Objekt → Protokoll meldet Felder, nicht „entfernt/hinzugefügt“
        var changes = server.Changes();
        Assert.Contains(changes, c => c.Contains("Profil „A“") && c.Contains("-crf 30"));
        Assert.Contains("Profil hinzugefügt: B", changes);
        Assert.Contains(changes, c => c.StartsWith("Mindestgröße"));
        Assert.DoesNotContain(changes, c => c.Contains("entfernt"));
    }

    /// <summary>Server im Testprozess: Anmeldung, zwei Clients, Live-Ereignisse, optimistische Sperre, Rechte.</summary>
    [Fact]
    public async Task Server_TwoClients_SeeSameStateAndRespectRights()
    {
        var dir = TempDir();
        Log.LegacyDir = Path.Combine(dir, "logs"); // nie die echten Altdateien anfassen
        Db.Open(Path.Combine(dir, "autocomp.db"));
        Log.Init();
        Users.Create("admin", "geheim123", Roles.Admin);
        Users.Create("anna", "geheim456", Roles.User);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var (app, _) = ServerHost.Build(port);
        await app.StartAsync();
        HubConnection? a = null, b = null;
        try
        {
            var admin = new ClientConfig { Address = $"localhost:{port}" };
            var (info, fingerprint) = await ServerConnection.Probe(admin);
            Assert.Equal(Protocol.Version, info.Protocol);
            admin.Fingerprint = fingerprint;
            var anna = new ClientConfig { Address = admin.Address, Fingerprint = fingerprint };

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ServerConnection.Login(admin, "admin", "falsch!!"));
            await Assert.ThrowsAnyAsync<Exception>(() => Connect(new ClientConfig { Address = admin.Address, Fingerprint = fingerprint }).StartAsync());
            // Falscher Fingerabdruck: kein Passwort an einen fremden Server
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                ServerConnection.Login(new ClientConfig { Address = admin.Address, Fingerprint = "AB:CD" }, "admin", "geheim123"));

            await ServerConnection.Login(admin, "admin", "geheim123");
            await ServerConnection.Login(anna, "anna", "geheim456");
            a = Connect(admin);
            b = Connect(anna);
            var jobsA = new ConcurrentQueue<JobDto>();
            var jobsB = new ConcurrentQueue<JobDto>();
            var settingsB = new TaskCompletionSource<string>();
            a.On<JobDto>(Protocol.JobChanged, jobsA.Enqueue);
            b.On<JobDto>(Protocol.JobChanged, jobsB.Enqueue);
            b.On<string>(Protocol.SettingsChanged, j => settingsB.TrySetResult(j));
            await a.StartAsync();
            await b.StartAsync();

            var state = await a.InvokeAsync<StateDto>(nameof(AutoCompHub.GetState));
            Assert.Equal("admin", state.Me.Name);

            // Admin speichert → anna bekommt den neuen Stand
            var s = Settings.FromJson(state.Settings);
            s.MinSizeMb = 5;
            s.Profiles.Insert(0, new Profile { Name = "Test", Extensions = "tst", Engine = Engine.Ffmpeg, Tag = "" });
            var rev = await a.InvokeAsync<int>(nameof(AutoCompHub.SaveSettings), s.ToJson());
            Assert.Equal(s.Revision + 1, rev);
            var pushed = Settings.FromJson(await settingsB.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(5, pushed.MinSizeMb);
            Assert.Equal(rev, pushed.Revision);

            // anna speichert auf veraltetem Stand → abgelehnt, nennt den Bearbeiter
            var stale = Settings.FromJson(state.Settings);
            stale.MinSizeMb = 7;
            var ex = await Assert.ThrowsAsync<HubException>(() => b.InvokeAsync<int>(nameof(AutoCompHub.SaveSettings), stale.ToJson()));
            Assert.Contains("admin", ex.Message);

            // Benutzer-Rolle: keine Werkzeugpfade, keine Benutzerverwaltung
            pushed.FfmpegPath = @"C:\fremd\ffmpeg.exe";
            await Assert.ThrowsAsync<HubException>(() => b.InvokeAsync<int>(nameof(AutoCompHub.SaveSettings), pushed.ToJson()));
            await Assert.ThrowsAsync<HubException>(() => b.InvokeAsync(nameof(AutoCompHub.CreateUser), "x", "12345678", Roles.User));

            // anna reiht eine (zu kleine) Datei ein → beide sehen den Job bis zum Ende, Protokoll nennt anna
            var file = Path.Combine(dir, "clip.tst");
            File.WriteAllBytes(file, new byte[1000]);
            File.SetLastWriteTime(file, DateTime.Now.AddMinutes(-1)); // „fertig geschrieben“ – kein Warten auf Stabilität
            await b.InvokeAsync(nameof(AutoCompHub.Add), new[] { file });
            for (var i = 0; i < 100 && !(Done(jobsA) && Done(jobsB)); i++) await Task.Delay(100);
            Assert.True(Done(jobsA) && Done(jobsB));
            Assert.Equal("anna", jobsA.Last(j => j.Input == file).User);
            Assert.Contains(Log.Query(DateTime.Today, 200), e => e.User == "anna" && e.File == file);

            // Dateiauswahl auf dem Server
            var entries = await b.InvokeAsync<List<DirEntry>>(nameof(AutoCompHub.ListDir), dir);
            Assert.Contains(entries, e => e.Name == "clip.tst" && !e.IsDir && e.Size == 1000);

            // Übersprungen (Mindestgröße) – oder Fehlgeschlagen, wenn kein ffmpeg da ist (CI); es geht um die Verteilung, nicht den Encoder
            bool Done(IEnumerable<JobDto> jobs) => jobs.Any(j => j.Input == file && j.State is JobState.Skipped or JobState.Failed);
        }
        finally
        {
            if (a is not null) await a.DisposeAsync();
            if (b is not null) await b.DisposeAsync();
            await app.StopAsync();
            await app.DisposeAsync();
            Db.Close();
            try { Directory.Delete(dir, true); } catch (IOException) { /* Encoder-Thread kann kurz noch zugreifen */ }
        }
    }

    static HubConnection Connect(ClientConfig cfg) => new HubConnectionBuilder()
        .WithUrl(new Uri(cfg.BaseUri, "hub"), o =>
        {
            o.AccessTokenProvider = () => Task.FromResult(cfg.Token);
            o.HttpMessageHandlerFactory = h =>
            {
                ((HttpClientHandler)h).ServerCertificateCustomValidationCallback = (_, c, _, _) => Protocol.Fingerprint(c!) == cfg.Fingerprint;
                return h;
            };
            o.WebSocketConfiguration = ws => ws.RemoteCertificateValidationCallback = (_, c, _, _) => Protocol.Fingerprint(c!) == cfg.Fingerprint;
        })
        .Build();
}
