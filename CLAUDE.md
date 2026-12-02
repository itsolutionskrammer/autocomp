# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

AutoComp is a Windows app (C# / .NET 10 WPF + WPF-UI) that automatically compresses videos with HandBrakeCLI or ffmpeg. Since 2.0 it is **server/client**: one PC runs a headless server (Kestrel + SignalR) that owns the queue, settings and data; any number of PCs control it through the WPF client. UI text, log messages, and code comments are German.

## Commands

```
dotnet build
dotnet test                                                     # xunit, src/AutoComp.Tests
dotnet test --filter "FullyQualifiedName~Server_TwoClients"     # single test
dotnet run --project src/AutoComp                               # client
```

- **Dev server without touching real data:** set `AUTOCOMP_DB` to a test path (it moves `Db.Dir`, i.e. DB, `server.pfx`, `client.json`), then run `AutoComp.exe --server` from `bin\Debug`. A client started with the same `AUTOCOMP_DB` connects to `localhost`.
- **Starting the dev client:** it exits silently while another client (e.g. an installed AutoComp) is running, because of the single-instance mutex `AutoComp.SingleInstance`; a second start only signals `AutoComp.ShowWindow`. For UI tests, host `App` in a harness project instead of going through `Program.Main`.
- **Releasing:** push a tag `vX.Y.Z`.
  - `.github/workflows/release.yml` takes the version from the tag (the csproj `<Version>` is ignored), runs `dotnet publish` (self-contained, win-x64), `vpk pack` (Velopack, Desktop + Start-menu shortcuts, icon), and `vpk upload github`.
  - `vpk` is a local dotnet tool (`dotnet tool restore`).
- **Git on Windows PowerShell 5.1:** pass commit messages with `git commit -F <file>`. Inline here-strings containing double quotes break and the commit silently fails.

## Architecture

**One exe, modes chosen in `Program.Main`** (`App.xaml.cs`), after the Velopack hooks:
- `--server` → `ServerHost.Run()`: no window; mutex `Global\AutoComp.Server` (Global because the scheduled task runs in session 0); `Db.Open`, `Log.Init`, Kestrel on port 8765 (HTTPS), startup scan, tool auto-download if missing, update loop.
- `--install-server <account>` → `ServerSetup.Install` (started elevated by the client wizard): asks the Windows password, registers the scheduled task "AutoComp Server" (boot trigger + 5-min repetition as watchdog, LogonType Password) via the Task Scheduler COM API, adds the firewall rule (domain/private only), starts the task.
- `--tray` (1.x autostart entry) → deletes the HKCU Run value and exits.
- otherwise the client: `App.OnStartup` loads `ClientConfig`, shows `ConnectWindow` if there is no token, then `MainWindow(new ServerConnection(config))`. `--restart` waits for the old instance's mutex (used after logout/relogin).

**Server** (`Server/`):
- `ServerHost.Build(port)` wires everything (also used by the integration test). `/api/info` (public), `/api/login` (name+password → token), `/hub` (token required: middleware checks header or `access_token` query).
- `AuthFilter` (hub filter) re-validates the token on **every** call, stores the user in `Context.Items["user"]` and sets `Log.CurrentUser`; maps expected exceptions to `HubException` with the German message.
- `ServerState`: shared `Settings` + `JobQueue`; forwards `JobAdded/JobRemoved`, `Job.PropertyChanged` (batched every 250 ms), `Log.Written`, `Stats.Changed`, pause, settings and tool progress to all clients (`Protocol.*` method names). `Send` must never throw (it runs inside `Log.Write`).
- **Settings concurrency:** `Settings.Revision` is an optimistic lock. `SaveSettings` rejects stale revisions and non-admin changes to tool paths (they are executables on the server). `Settings.CopyFrom` merges by `Id` so the change log reports fields. `lock (Settings.Sync)` guards profile/folder access between hub calls, encoder and scan.
- `Users`: PBKDF2 (210k, SHA-256), tokens random 32 bytes stored only as SHA-256 with 30-day sliding expiry, in-memory lockout after 5 failures, at least one admin must remain. Roles `Administrator` / `Benutzer`.
- Certificate: self-signed, created on first start, `Db.Dir\server.pfx` DPAPI-protected. Clients pin its SHA-256 fingerprint (`ServerHost.Fingerprint`); loopback is trusted without asking.

**Client** (`Client/`):
- `ServerConnection`: `HubConnection` with pinning + endless reconnect; mirrors `Jobs` (client-side `Job` objects), `LogEntries`, a local editable `Settings` copy. Incoming `SettingsChanged` replaces the copy only if it has no unsaved edits; `SaveSettings` sends it and on conflict reloads the server state.
- `ClientConfig` → `Db.Dir\client.json` (address, fingerprint, user, DPAPI-protected token, theme).
- `RemoteBrowser`: file/folder picker over `ListDir` on the server. Drag & drop only for UNC paths (mapped drives are translated via `WNetGetConnection`), any path on the host itself.
- `MainWindow`: code-behind only. Nav `ListBox` index maps to `Pages` (Warteschlange, Profile, Ordner & Ausgabe, Statistik, Protokoll, Benutzer, Einstellungen) — keep both in the same order. Settings are saved on page switch and on close.

**Updates:**
- The server updates itself (every 6 h, only when idle; admins can trigger it) with `ApplyUpdatesAndRestart(["--server"])`.
- Velopack's updater kills **every** process running from the app folder. So the client on the server PC (`ClientConfig.IsLocal`) never applies updates itself — it would kill the server without restarting it as server; it gets replaced by the server's update. Remote clients self-update.

**Data locations (critical for "nothing may be lost on update"):**
- **`%AppData%\AutoComp\`** (`Db.Dir`): `autocomp.db` (SQLite, WAL: settings, log, job stats, known files, users, sessions), `server.pfx`, `client.json`, `presets\` (imported HandBrake preset JSONs). Velopack never touches `%AppData%`.
- Velopack **replaces `%LocalAppData%\AutoComp\current` on every update** and **wipes `%LocalAppData%\AutoComp` on install/uninstall**. Never store user data there.
- **`%LocalAppData%\AutoComp\tools`** holds the downloaded HandBrakeCLI/ffmpeg; the server re-downloads them if missing.

**`Db.cs`**:
- **Single shared connection** behind a lock: `Db.Use(...)`, `Db.Cmd(...)`, `Db.Transaction(...)`.
- **Schema migrations:** the `Migrations` array is **append-only**; each entry bumps `PRAGMA user_version`. Before upgrading an existing DB a `VACUUM INTO autocomp.db.vor-schema-N.bak` backup is made. An unreadable DB must throw, never be overwritten. v3 (2.0) added `users`, `sessions`, `log.user`.
- **`KnownFiles`:** files known to carry the tag (path + size + mtime + tag) so scans skip them without ffprobe.
- **Time format:** local-time text `yyyy-MM-dd HH:mm:ss.fff`, compared as strings.

**Processing pipeline** (server side, unchanged from 1.x):
- **`JobQueue.cs`:** thread-safe list + events (no Dispatcher). `Add`/`AddFile` from clients, `FileSystemWatcher` or `ScanFolders`; `Loop` is a single worker over a `Channel<Job>`. `Job.User` = who queued it; `Loop` sets `Log.CurrentUser` per job so log entries carry the user. `Job.TagProbe` / `Job.TryClaim` coordinate scan and worker.
- **`Encoder.Run`:** wait until stable (`FileShare.Read`) → size/tag checks → encode to `*.autocomp.tmp.<ext>` → optional ffmpeg tag remux → duration check (±2 s) → optional discard if larger → `File.Move(overwrite: true)`; original to the recycle bin via silent `SHFileOperation` (no UI: session 0) only if the target differs and the drive is fixed.
- **Pure helpers** (`OutputName`, `EncodeArgs`, `TagArgs`, progress parsers) are what the unit tests cover.

**Logging** (`Log.cs`): DB `log` table (30-day retention) + `Log.Written` event. `Log.*` is a no-op until `Log.Init()`. `Log.CurrentUser` (AsyncLocal) fills the `user` column. `Settings.Save()` logs a human-readable diff (`Settings.Changes()`).

## Gotchas

- **WPF-UI styles:** WPF-UI doesn't define keyed styles for every control. `BasedOn="{StaticResource {x:Type ListViewItem}}"` crashed at XAML load; set attributes inline instead.
- **SelectionChanged during load:** `SelectionChanged`/`TextChanged` handlers fire during `InitializeComponent` before later-named elements exist. Guard them.
- **Pack URIs:** use `pack://application:,,,/AutoComp;component/Assets/autocomp.ico` so test harnesses can resolve it.
- **Tests and real data:** tests must never open the default DB path. Use `Db.Open(tempPath)` and set `Log.LegacyDir` before `Log.Init()`. DB tests share the static `Db` → put them in `[Collection("Db")]`. `UpdateManager` throws without `VelopackApp.Run()`, so the server creates it lazily.
- **UI automation:** drive the app via UIAutomation/Win32 messages, never global keystrokes. `PrintWindow` captures of owned dialogs can be stale — use a screen capture. A button that opens a modal dialog blocks the UIA `Invoke` call; invoke it from a background job.
- **XML comments** in the csproj must not contain `--`.
