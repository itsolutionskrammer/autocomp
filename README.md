# AutoComp

Komprimiert Videos automatisch mit HandBrakeCLI oder ffmpeg – mit Einstellungen pro Container, optionalem Metadaten-Tag und Umbenennung.

## Funktionen
- **Ordner überwachen** + Drag & Drop / „Dateien hinzufügen“; eine Datei nach der anderen, Encoder läuft mit niedriger Priorität.
- **Profile pro Container** (Dateiendungen): Werkzeug, Argumente, Ausgabe-Container, Tag (`key=value`), Umbenennungsmuster (`{name} {ext} {date} {profile}`).
- **Schutz vor Datenverlust**: Encode in Temp-Datei, Dauer wird gegen das Original geprüft, Original nur in den Papierkorb (nie auf Netz-/Wechsellaufwerken).
- **Kein Doppel-Komprimieren**: Dateien mit gesetztem Tag werden übersprungen.
- Einrichtungsassistent beim ersten Start (lädt HandBrakeCLI + ffmpeg von GitHub), Tray-Betrieb, Autostart, Hell/Dunkel.
- Installer + automatische Updates über [Velopack](https://velopack.io) und GitHub Releases.

## Entwickeln
```
dotnet test
dotnet run --project src/AutoComp
```
Daten (Einstellungen, Protokoll, Statistik): `%AppData%\AutoComp\autocomp.db` (SQLite; bleibt bei Updates, Neuinstallation und Deinstallation erhalten) · Werkzeuge: `%LocalAppData%\AutoComp\tools`

## Release
Tag pushen: `git tag v1.0.1 && git push --tags` → der Workflow baut `AutoComp-win-Setup.exe` und veröffentlicht die Release.
   Installierte Versionen finden das Update beim Start.

Lokal: `dotnet publish src/AutoComp -c Release -r win-x64 --self-contained -o publish` und
`dotnet vpk pack -u AutoComp -v 1.0.0 -p publish -e AutoComp.exe --shortcuts Desktop,StartMenuRoot -i src/AutoComp/Assets/autocomp.ico -o releases`.
