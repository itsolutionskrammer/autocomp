# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

AutoComp is a Windows tray app (C# / .NET 10 WPF + WPF-UI) that automatically compresses videos with HandBrakeCLI or ffmpeg. UI text, log messages, and code comments are German.

## Commands

```
dotnet build
dotnet test                                                     # xunit, src/AutoComp.Tests
dotnet test --filter "FullyQualifiedName~Db_MigratesOnce"       # single test
dotnet run --project src/AutoComp
```

- **Starting the dev build:** it exits silently while an installed AutoComp is running, because of the single-instance mutex `AutoComp.SingleInstance`. A second start only signals the running instance (`AutoComp.ShowWindow` event) to show its window.
- **Releasing:** push a tag `vX.Y.Z`.
  - `.github/workflows/release.yml` then takes the version from the tag (the csproj `<Version>` is ignored), runs `dotnet publish` (self-contained, win-x64), `vpk pack` (Velopack, with Desktop and Start-menu shortcuts and the icon), and `vpk upload github`.
  - Installed apps update via `UpdateManager` + `GithubSource`.
  - `vpk` is a local dotnet tool (`dotnet tool restore`).
- **Git on Windows PowerShell 5.1:** pass commit messages with `git commit -F <file>`. Inline here-strings containing double quotes break and the commit silently fails.

## Architecture

**Startup** (`App.xaml.cs`): `Program.Main` runs these steps in order:
1. Velopack hooks.
2. Mutex/show-signal.
3. `App.OnStartup`, which in turn:
   - opens the DB with `Db.Open()`,
   - initializes logging with `Log.Init()`,
   - loads settings with `Settings.Load()`,
   - runs the setup wizard if this is the first run or the tools are missing,
   - creates `MainWindow`; it stays hidden in the tray when started with `--tray` (autostart via the HKCU Run key).

`ShutdownMode=OnExplicitShutdown`; closing the window hides it to the tray.

**Data locations (critical for "nothing may be lost on update"):**
- **`%AppData%\AutoComp\autocomp.db`** (SQLite, WAL) holds settings, log, job stats, and known files.
  - Velopack never touches `%AppData%`.
  - Velopack does **replace `%LocalAppData%\AutoComp\current` on every update** and **wipes `%LocalAppData%\AutoComp` on install/uninstall**. Never store user data there.
- **`%LocalAppData%\AutoComp\tools`** holds the downloaded HandBrakeCLI/ffmpeg. If they are missing, the wizard runs again.
- **`%AppData%\AutoComp\presets`** holds copies of imported HandBrake preset JSONs. They stay as files because HandBrakeCLI needs a path.

**`Db.cs`**:
- **Single shared connection:** one connection behind a lock. All access goes through `Db.Use(...)`, `Db.Cmd(...)`, and `Db.Transaction(...)` (raw BEGIN/COMMIT).
- **Schema migrations:** the `Migrations` array is **append-only** and each entry bumps `PRAGMA user_version`. Before upgrading an existing DB, a `VACUUM INTO autocomp.db.vor-schema-N.bak` backup is made. An unreadable DB must throw (the app shows an error and exits), never be overwritten.
- **`KnownFiles`:** caches files known to carry the tag (path + size + mtime + tag) so folder scans can skip them without running ffprobe.
- **Time format:** times are stored as local-time text `yyyy-MM-dd HH:mm:ss.fff`, compared as strings.

**Legacy formats (≤ 1.0.5):**
- `settings.json` and the JSON-lines log files in `%LocalAppData%\AutoComp\logs` are imported once on first start.
- `Settings.cs` and `Log.cs` handle this. The settings file is renamed to `settings.json.übernommen`; the log files are deleted only after the commit.

**Processing pipeline:**
- **`JobQueue.cs`:**
  - `Add`/`AddFile`: enqueue from manual adds, drag & drop, `FileSystemWatcher`, or `ScanFolders`.
  - `Loop`: a single worker over a `Channel<Job>`, one encode at a time.
  - `ScanFolders`: enqueues immediately, then pre-probes tags in parallel and silently removes already-tagged jobs.
  - **Coordination with the worker:** `Job.TagProbe` (one shared ffprobe per job; a failure is not cached) and `Job.TryClaim` (exactly one of the scan or the worker owns a job).
- **`Encoder.Run`** (`Encoder.cs`) runs these steps:
  1. `WaitUntilStable`: opens with `FileShare.Read` to detect writers while still letting ffprobe read.
  2. Size and tag checks; a file that already has the tag is skipped.
  3. Encode to `*.autocomp.tmp.<ext>` in the target folder.
  4. Optional ffmpeg remux to set the tag. For MP4, `-movflags use_metadata_tags` is used only for non-standard keys, so the Explorer can show standard ones like `comment`.
  5. Compare durations (±2 s).
  6. Optionally discard the result if it is larger.
  7. `File.Move(overwrite: true)`. The same target name overwrites, including the original. Only if the target differs is the original sent to the recycle bin (fixed drives only).
- **Pure helpers** (`OutputName`, `EncodeArgs`, `TagArgs`, progress parsers) are what the unit tests cover.
- **`Job.Finish`** writes a log entry and calls `Stats.Record`. Only jobs that actually started encoding (`EncodeStarted` set) are recorded.

**Logging** (`Log.cs`):
- Every action is logged to the DB `log` table with 30-day retention, plus `Log.Entries` (an ObservableCollection, newest first) for the Protokoll page.
- `Log.*` is a no-op until `Log.Init()`, so tests don't need a DB.
- `Settings.Save()` logs a human-readable diff of changes (reflection snapshot in `Settings.Changes()`).

**UI** (`MainWindow.xaml(.cs)`):
- Code-behind only, no MVVM framework.
- **Navigation:** a nav `ListBox` index maps to `Pages` (Warteschlange, Profile, Ordner & Ausgabe, Statistik, Protokoll, Einstellungen). Keep both in the same order.
- **Update banner:** custom-built, because the WPF-UI `InfoBar` didn't render buttons.

## Gotchas

- **WPF-UI styles:** WPF-UI doesn't define keyed styles for every control. `BasedOn="{StaticResource {x:Type ListViewItem}}"` crashed at XAML load; set attributes inline instead.
- **SelectionChanged during load:** `SelectionChanged`/`TextChanged` handlers fire during `InitializeComponent` before later-named elements exist. Guard them (e.g. only refresh when the page is visible).
- **Pack URIs:** use the assembly-qualified form `pack://application:,,,/AutoComp;component/Assets/autocomp.ico`, so test harnesses that host `MainWindow` can resolve it.
- **Tests and real data:**
  - Tests must not call `Settings.Load()` against the default DB path; it would migrate or modify the real `%AppData%` data.
  - Use `Db.Open(tempPath)`. Data paths follow `Db.FilePath`, and `Log.LegacyDir` is settable for this purpose.
- **UI automation:** when driving the installed app for testing, use UIAutomation/Win32 messages, never global keystrokes (they go to whatever window has focus).
