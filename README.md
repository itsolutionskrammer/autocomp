# AutoComp

Komprimiert Videos automatisch mit HandBrakeCLI oder ffmpeg – mit Einstellungen pro Container, optionalem Metadaten-Tag und Umbenennung.
Ein Debian- oder Windows-PC (**Server**) komprimiert dauerhaft im Hintergrund, auch ohne angemeldeten Benutzer; bedient wird er von beliebig vielen Windows-PCs und Macs (Apple-Prozessoren) über die **AutoComp-App**.

## Funktionen
- **Ordner überwachen** + „Dateien hinzufügen“ (Dateiauswahl auf dem Server) / Drag & Drop von Netzwerkpfaden; eine Datei nach der anderen, Encoder läuft mit niedriger Priorität.
- **Profile pro Container** (Dateiendungen): Werkzeug, Argumente, Ausgabe-Container, Tag (`key=value`), Umbenennungsmuster (`{name} {ext} {date} {profile}`).
- **Hardware-Kodierung** pro Profil (H.264, H.265, AV1) mit der Grafikkarte des Servers – NVIDIA NVENC, Intel Quick Sync oder AMD AMF werden automatisch erkannt; kann die Grafikkarte das Format nicht, komprimiert der Prozessor.
- **Schutz vor Datenverlust**: Encode in Temp-Datei, Dauer wird gegen das Original geprüft, Original nur in den Papierkorb (nie auf Netz-/Wechsellaufwerken).
- **Kein Doppel-Komprimieren**: Dateien mit gesetztem Tag werden übersprungen.
- **Auslastung** (Linux-Server): Prozessor, Arbeitsspeicher, Netzwerk und CPU-Temperatur der letzten Stunde als Kurven, freier Platz der Ordner.
- **Active Directory (optional)**: Anmeldung mit Domänenkonten über LDAPS. Rechte per Gruppe (eine für Administratoren, eine für Benutzer, verschachtelte Gruppen zählen mit). Einrichten als Administrator unter „Benutzer“ → „Active Directory“: Domänencontroller, Domäne, Gruppen und ein Dienstkonto mit Leserechten; beim ersten Test das Zertifikat des DC bestätigen. Der Server prüft angemeldete AD-Benutzer alle 15 Minuten – wer aus den Gruppen fliegt oder deaktiviert wird, ist abgemeldet. Lokale Benutzer funktionieren weiter; mindestens ein lokaler Administrator bleibt immer (falls das AD ausfällt).
- **Mehrere Benutzer**: eigene AutoComp-Konten (Administrator/Benutzer), Protokoll zeigt, wer was ausgelöst hat; alle Apps sehen Warteschlange, Einstellungen und Protokoll live.
- **Sicher im LAN**: HTTPS mit eigenem Zertifikat, die App prüft dessen Fingerabdruck; Firewall-Freigabe nur für private/Domänen-Netzwerke.
- Installer + automatische Updates über [Velopack](https://velopack.io) und GitHub Releases (Server aktualisiert sich selbst, wenn nichts läuft).

## Server auf Debian (empfohlen)
Debian 13 (amd64). `autocomp-server_amd64.deb` aus der neuesten Release laden, dann:
```
sudo apt install ./autocomp-server_amd64.deb        # mit ffmpeg, HandBrakeCLI, Intel-Treibern; startet den Dienst „autocomp“
sudo autocomp-freigabe //nas/videos /mnt/videos     # SMB-Freigabe dauerhaft einbinden (fragt Benutzer/Passwort)
sudo autocomp-admin NAME                            # ersten Administrator anlegen
```
Danach in der App mit dem Debian-Rechner verbinden (Name oder IP) und Ordner unter `/mnt/...` wählen.
- **Weboberfläche:** `https://<debian-rechner>:8765` im Browser (auch am Handy), Anmeldung mit denselben Benutzern wie in der App. Übersicht, Warteschlange (hinzufügen, abbrechen, pausieren), Statistik, Auslastung, Protokoll; Profile, Ordner, Benutzer und Einstellungen weiter in der App. Das Zertifikat ist selbstsigniert – der Browser warnt beim ersten Aufruf, einmal „Weiter zu …“ bestätigen.
- Der Dienst läuft immer: Start mit dem Rechner, Neustart nach Absturz oder Update (`systemctl status autocomp`, Protokoll: `journalctl -u autocomp` bzw. in der App).
- Updates installiert der Server selbst (alle 6 h, wenn nichts läuft, oder in der App „Server aktualisieren“).
- Neue Dateien auf Freigaben erkennt Linux nicht sofort: der Server scannt alle 5 Minuten. Drag & Drop von `\\nas\videos\…` aus der Windows-App wird auf die eingebundene Freigabe umgesetzt.
- Originale werden auf dem Debian-Server nie gelöscht (kein Papierkorb).
- Firewall (falls aktiv): Port 8765/TCP freigeben, z.B. `sudo ufw allow from 192.168.0.0/16 to any port 8765 proto tcp`.
- Daten: `/var/lib/autocomp` (bleibt bei Updates; `sudo apt purge autocomp-server` löscht sie).
- Umzug vom Windows-Server: Debian neu einrichten, in den Apps neu verbinden (neuer Fingerabdruck), dann auf dem Windows-PC unter „Apps“ AutoComp deinstallieren oder den Dienst stoppen (`sc stop AutoComp` und `sc config AutoComp start= disabled`).

## Einrichten (Windows-Server und Apps)
1. **Server-PC**: `AutoComp-win-Setup.exe` installieren → „Diesen PC als Server einrichten“ → ersten Administrator anlegen → Windows fragt nach Adminrechten und dem Passwort des Windows-Kontos (für den Windows-Dienst „AutoComp Server“: startet mit Windows und nach einem Absturz oder Update von selbst neu). Werkzeuge lädt der Server selbst herunter.
2. **Weitere PCs**: dieselbe Setup-Datei installieren → „Mit einem AutoComp-Server verbinden“ → Name/IP des Servers → Fingerabdruck mit dem auf dem Server (Einstellungen → Verbindung) vergleichen → anmelden.
3. **Mac** (M1 und neuer): `AutoComp-mac-Portable.zip` aus der Release laden, entpacken, `AutoComp.app` in „Programme“ ziehen. Die App ist nicht von Apple signiert: beim ersten Öffnen blockiert macOS sie – unter **Systemeinstellungen → Datenschutz & Sicherheit → „Dennoch öffnen“** freigeben. Meldet macOS „beschädigt“, einmal im Terminal `xattr -dr com.apple.quarantine /Applications/AutoComp.app` ausführen. Danach wie unter 2. verbinden; Updates installiert die App selbst.
4. Benutzer legt ein Administrator unter **Benutzer** an.

Pfade (überwachte Ordner, Ausgabe, Dateien) gelten immer **auf dem Server**. Windows-Server: Netzlaufwerke als UNC-Pfad angeben (`\\nas\videos`) – Laufwerksbuchstaben aus der Windows-Anmeldung gibt es für den Server nicht.

## Entwickeln
```
dotnet test
dotnet run --project src/AutoComp            # App (Windows)
dotnet run --project src/AutoComp.Mac        # Mac-App (läuft zum Testen auch unter Windows)
src\AutoComp\bin\Debug\net10.0-windows\AutoComp.exe --server
```
Zum Testen ohne echte Daten `AUTOCOMP_DB` auf eine Test-Datenbank setzen (gilt für Server und App).

Daten (Einstellungen, Protokoll, Statistik, Benutzer): `%AppData%\AutoComp\autocomp.db` (SQLite; bleibt bei Updates, Neuinstallation und Deinstallation erhalten), dazu `server.pfx` (Zertifikat) und `client.json` (Verbindung der App) · Werkzeuge: `%LocalAppData%\AutoComp\tools`

## Release
Tag pushen: `git tag v2.0.0 && git push --tags` → der Workflow baut `AutoComp-win-Setup.exe` (Windows), danach auf einem Mac-Runner `AutoComp-mac-Portable.zip` (Kanal `mac`) und auf Ubuntu `autocomp-server_amd64.deb` (`packaging/debian/build-deb.sh`) in dieselbe Release.

Lokal: `dotnet publish src/AutoComp -c Release -r win-x64 --self-contained -o publish` und
`dotnet vpk pack -u AutoComp -v 2.0.0 -p publish -e AutoComp.exe --shortcuts Desktop,StartMenuRoot -i src/AutoComp/Assets/autocomp.ico -o releases`.
