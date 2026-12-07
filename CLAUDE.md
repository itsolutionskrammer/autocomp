# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

AutoComp (C# / .NET 10) automatically compresses videos with HandBrakeCLI or ffmpeg. Since 2.0 it is **server/client**: one PC (Debian since 2.4 via `.deb`, or Windows) runs a headless server (Kestrel + SignalR) that owns the queue, settings and data; any number of PCs control it through the WPF client, Macs (Apple Silicon) through an Avalonia client. UI text, log messages, and code comments are German.

## Commands

```
dotnet build
dotnet test                                                     # xunit, src/AutoComp.Tests
dotnet test --filter "FullyQualifiedName~Server_TwoClients"     # single test
dotnet run --project src/AutoComp                               # Windows client
dotnet run --project src/AutoComp.Mac                           # Mac client (also runs on Windows for testing)
```

- **Dev server without touching real data:** set `AUTOCOMP_DB` to a test path (it moves `Db.Dir`, i.e. DB, `server.pfx`, `client.json`), then run `AutoComp.exe --server` from `bin\Debug`. A client started with the same `AUTOCOMP_DB` connects to `localhost`.
  - On the user's machine the real server (Windows service "AutoComp") holds port 8765 and the `Global\AutoComp.Server` mutex, so `--server` exits silently. Instead host `Db.Open(); Log.Init(); ServerHost.Build(8766)` + `StartBackgroundWork(checkUpdates: false)` in a harness project with `AUTOCOMP_DB` pointing to test data. Never test against the real server on 8765.
- **Starting the dev client:** it exits silently while another client (e.g. an installed AutoComp) is running, because of the single-instance mutex `AutoComp.SingleInstance`; a second start only signals `AutoComp.ShowWindow`. For UI tests, host `App` in a harness project instead of going through `Program.Main`.
- **Releasing:** push a tag `vX.Y.Z`.
  - `.github/workflows/release.yml` takes the version from the tag (the csproj `<Version>` is ignored), runs `dotnet publish` (self-contained, win-x64), `vpk pack` (Velopack, Desktop + Start-menu shortcuts, icon), and `vpk upload github`.
  - Then a `macos-latest` job publishes `AutoComp.Mac` for osx-arm64 and runs `vpk bundle` → `vpk pack --channel mac` → `vpk upload --merge` into the same release. The `mac` channel keeps its file names apart from Windows'. `vpk pack` for macOS only runs on macOS.
  - **Mac signing (no Apple developer account):** ad-hoc `codesign -s -`. `vpk pack` adds `UpdateMac`/`sq.version` *after* any earlier signing and breaks the seal (macOS then says "beschädigt"), so the workflow re-signs the `.app` inside the Portable zip after packing and re-zips it with `ditto` (keeps signature xattrs). When checking a downloaded zip on Windows, `._*` entries are those xattrs, not files.
  - `vpk` is a local dotnet tool (`dotnet tool restore`).
  - A `linux` job (ubuntu) publishes `src/AutoComp.Server` for linux-x64 and runs `packaging/debian/build-deb.sh` → `autocomp-server_amd64.deb` (fixed name: `autocomp-update` downloads `releases/latest/download/autocomp-server_amd64.deb`). Files in `packaging/` must stay LF (`.gitattributes`).
- **Shell tool gotcha:** the Bash tool collapses `\\` in heredocs/inline Python (C# strings with UNC paths got corrupted). Write files containing backslashes with the Write/Edit tools.
- **Git on Windows PowerShell 5.1:** pass commit messages with `git commit -F <file>`. Inline here-strings containing double quotes break and the commit silently fails.

## Architecture

**One exe, modes chosen in `Program.Main`** (`App.xaml.cs`), after the Velopack hooks:
- `--server` → `ServerHost.Run()`: no window; mutex `Global\AutoComp.Server` (Global because the service runs in session 0); `AddWindowsService` makes the same `--server` mode work under the SCM; `Db.Open`, `Log.Init`, Kestrel on port 8765 (HTTPS), startup scan, tool auto-download if missing, update loop.
- `--install-server <account>` → `App { InstallAccount }.Run()` → `OnStartup` → `ServerSetup.Install` (started elevated by the client wizard): asks the Windows password, grants `SeServiceLogonRight` and checks the password with `LogonUser(LOGON32_LOGON_SERVICE)`, creates/updates the service "AutoComp" (delayed auto start, recovery: restart after 30 s, also on non-crash failures) via P/Invoke (`Server/Native.cs`, the password never goes over a command line), adds the firewall rule (domain/private only), stops the old server, starts the service.
  - 2.0–2.2 used a scheduled task "AutoComp Server" (its boot-trigger repetition only ran after a reboot). The host client offers the switch (Einstellungen → "Server als Windows-Dienst"); the task is deleted only after the service is running, otherwise the service is removed and the task restarted.
- `--tray` (1.x autostart entry) → deletes the HKCU Run value and exits.
- otherwise the client: `App.OnStartup` loads `ClientConfig`, shows `ConnectWindow` if there is no token, then `MainWindow(new ServerConnection(config))`. `--restart` waits for the old instance's mutex (used after logout/relogin).

**Projects:** `AutoComp.Core` (net10.0, no UI): processing (`Db`, `Encoder`, `JobQueue`, `Log`, `Settings`, `Stats`, `Tools`, `Users`), `Protocol`, `ServerPath` (server paths may be Windows or Linux) and the client connection (`ServerConnection`, `ClientConfig`). `AutoComp.Server` (net10.0, Exe): `ServerHost`, `AutoCompHub`, `Mounts`; standalone on Linux (`ServerMain`: `--add-admin NAME` or run), referenced as a library by the WPF exe (`ValidateExecutableReferencesMatchSelfContained=false`). `AutoComp` (WPF, net10.0-windows): Windows service setup (`Server/ServerSetup`, `Native`), Windows client. `AutoComp.Mac` (Avalonia): Mac client, same pages as the WPF client in its own XAML – a client change usually has to be made in both.

**Linux server (Debian package, `packaging/debian/`):** systemd unit `autocomp` (`Type=notify` via `AddSystemd`, user `autocomp`, `AUTOCOMP_DB=/var/lib/autocomp/autocomp.db`, `Restart=always`). Platform branches use `OperatingSystem.IsWindows()/IsLinux()`: certificate unencrypted with mode 600 instead of DPAPI; tools from apt (`/usr/bin/HandBrakeCLI`, `/usr/bin/ffmpeg`, no download); no recycle bin (originals kept); `ListDir("")` lists `/`; UNC paths from Windows clients are mapped to CIFS mounts via `/proc/mounts` (`Mounts`); no FileSystemWatcher (inotify misses changes on SMB made by other machines and registering every subdirectory over the network took minutes, blocking `SaveSettings` → self-conflicts); instead a scan every `JobQueue.ScanInterval` (5 min, `ScanFolders(periodic: true)`). `RestartWatchers` only rebuilds when the folder signature changed. Updates: GitHub API `releases/latest` (only once the `.deb` asset exists) → `sudo -n /usr/lib/autocomp/autocomp-update` (sudoers allows only that script without args; it downloads the official package itself and installs it detached via `systemd-run`). Load page ("Auslastung"): `SystemMonitor` samples /proc/stat, /proc/meminfo, /proc/net/dev and /sys/class/thermal every 5 s (one hour in memory); clients poll `GetMetrics` only while the page is open and draw `Polyline`s via `Chart.Points` (no chart library). Helpers: `autocomp-admin NAME`, `autocomp-freigabe //nas/x /mnt/x` (credentials file + fstab `x-systemd.automount`).

**Server** (`src/AutoComp.Server/`):
- `ServerHost.Build(port)` wires everything (also used by the integration test). `/api/info` (public), `/api/login` (name+password → token), `/hub` (token required: middleware checks header or `access_token` query), everything else → web UI.
- **Web UI** (`src/AutoComp.Server/wwwroot`, flat folder – resource names would differ by OS with subfolders): plain HTML/CSS/JS, no build step, embedded into the DLL and served by `WebFile` (CSP, no inline scripts). Logs in via `/api/login`, token in `localStorage`, then uses the same hub methods as the apps (`signalr.min.js` vendored from npm `@microsoft/signalr`). Escape every server string with `esc()` (file names come from shares). Covers dashboard/queue/stats/load/log only; settings, profiles and users stay in the apps.
- `AuthFilter` (hub filter) re-validates the token on **every** call, stores the user in `Context.Items["user"]` and sets `Log.CurrentUser`; maps expected exceptions to `HubException` with the German message.
- `ServerState`: shared `Settings` + `JobQueue`; forwards `JobAdded/JobRemoved`, `Job.PropertyChanged` (batched every 250 ms), `Log.Written`, `Stats.Changed`, pause, settings and tool progress to all clients (`Protocol.*` method names). `Send` must never throw (it runs inside `Log.Write`).
- **Settings concurrency:** `Settings.Revision` is an optimistic lock. `SaveSettings` rejects stale revisions and non-admin changes to tool paths (they are executables on the server). `Settings.CopyFrom` merges by `Id` so the change log reports fields. `lock (Settings.Sync)` guards profile/folder access between hub calls, encoder and scan.
- **Active Directory** (`ActiveDirectory.cs`, `Ldap.cs` in Core): optional, config in table `directory` (not `Settings` – those go to every client; the service-account password never leaves the server). Own minimal LDAP client over `SslStream` + `System.Formats.Asn1` (bind, search, Who am I) because System.DirectoryServices.Protocols on Linux can't pin certificates; the DC certificate is pinned by SHA-256 like the server's. Login: local users first, otherwise bind as the user → `WhoAmI` → must be in the service account's domain → group check via `memberOf:1.2.840.113556.1.4.1941:` with the service account. AD users get a `users` row with `source='ad'` (no password), role refreshed on login and every 15 min (`ServerState.DirectoryLoop`); AD unreachable = sessions kept. `Users.SessionsEnded` → `AuthFilter.Disconnect` aborts open hub connections. Tests run against `FakeDc` (in AutoComp.Tests), which evaluates the filters.
- `Users`: PBKDF2 (210k, SHA-256), tokens random 32 bytes stored only as SHA-256 with 30-day sliding expiry, in-memory lockout after 5 failures (also for AD logins), at least one *local* admin must remain. Roles `Administrator` / `Benutzer`.
- Certificate: self-signed, created on first start, `Db.Dir\server.pfx` DPAPI-protected. Clients pin its SHA-256 fingerprint (`Protocol.Fingerprint`); loopback is trusted without asking.

**Client** (`AutoComp.Core/ServerConnection.cs` + `src/AutoComp/Client/`, `src/AutoComp.Mac/`):
- `ServerConnection`: UI-framework neutral (raises events through the `SynchronizationContext` it was created on); `HubConnection` with pinning + endless reconnect; mirrors `Jobs` (client-side `Job` objects), `LogEntries`, a local editable `Settings` copy. Incoming `SettingsChanged` replaces the copy only if it has no unsaved edits; `SaveSettings` sends it and on conflict reloads the server state.
- `ClientConfig` → `Db.Dir\client.json` (address, fingerprint, user, token, theme). Token DPAPI-protected on Windows; on macOS plain with file mode 600.
- Hub method names are plain strings in Core/Mac (they can't reference `AutoCompHub`); renaming a hub method breaks them silently.
- Server paths are Windows paths: on the Mac use `\`-aware helpers, not `Path.GetFileName/GetDirectoryName`.
- `RemoteBrowser`: file/folder picker over `ListDir` on the server. Drag & drop only for UNC paths (mapped drives are translated via `WNetGetConnection`), any path on the host itself.
- `MainWindow`: code-behind only. Nav `ListBox` index maps to `Pages` (Warteschlange, Profile, Ordner & Ausgabe, Statistik, Auslastung, Protokoll, Benutzer, Einstellungen) — keep both in the same order. Settings are saved on page switch and on close.

**Updates:**
- The server updates itself (every 6 h, only when idle; admins can trigger it). As a service: `WaitExitThenApplyUpdates(restart: false)` and kill itself, so the SCM recovery restarts the new version (a Velopack restart would run it outside the service). Without service: `ApplyUpdatesAndRestart(["--server"])`.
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
- **`new App()` without `Run()`:** WPF's `Application` constructor queues `OnStartup`; the first nested message loop (e.g. a dialog's `ShowDialog`) fires it and starts the client. Modes that need WPF windows go through `App.Run()` and branch in `OnStartup`.
- **Avalonia:** selection handlers fire during `InitializeComponent` (XAML `SelectedIndex`) – `MainWindow` assigns `_con` after it and handlers check `_con is null`. A converter returning `null` for `Foreground` makes text invisible (not "default color"); color via `Classes.x="{Binding …}"` + styles instead. Dialogs are separate top-level windows (find them by window handle in UI automation).
