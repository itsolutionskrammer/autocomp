using System.IO;
using Microsoft.Data.Sqlite;

namespace AutoComp;

/// <summary>
/// Eine SQLite-Datei für Einstellungen, Protokoll und Statistik: %AppData%\AutoComp\autocomp.db.
/// Bewusst nicht im Programmordner: Velopack ersetzt %LocalAppData%\AutoComp\current bei jedem Update
/// und leert %LocalAppData%\AutoComp bei Neuinstallation/Deinstallation – %AppData% fasst es nie an.
/// </summary>
public static class Db
{
    /// <summary>AUTOCOMP_DB: anderer Datenordner zum Testen (Server + Client), damit echte Daten unberührt bleiben.</summary>
    public static string FilePath { get; private set; } = Environment.GetEnvironmentVariable("AUTOCOMP_DB") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutoComp", "autocomp.db");
    public static string Dir => Path.GetDirectoryName(FilePath)!;

    /// <summary>Lokale Zeit als Text – sortiert und vergleicht korrekt als String.</summary>
    public const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";
    public static string Time(DateTime t) => t.ToString(TimeFormat, System.Globalization.CultureInfo.InvariantCulture);
    public static DateTime ParseTime(string s) => DateTime.ParseExact(s, TimeFormat, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Schema-Stufen. NUR ANHÄNGEN, nie ändern oder löschen: jede Stufe hebt user_version um 1,
    /// so wird eine Datenbank aus jeder älteren Version verlustfrei hochgezogen.
    /// </summary>
    static readonly string[] Migrations =
    [
        """
        CREATE TABLE settings (id INTEGER PRIMARY KEY CHECK (id = 1), json TEXT NOT NULL, updated TEXT NOT NULL);
        CREATE TABLE log (id INTEGER PRIMARY KEY, time TEXT NOT NULL, level INTEGER NOT NULL, area TEXT NOT NULL,
                          message TEXT NOT NULL, file TEXT);
        CREATE INDEX log_time ON log(time);
        CREATE TABLE jobs (id INTEGER PRIMARY KEY, finished TEXT NOT NULL, file TEXT NOT NULL, profile TEXT, engine TEXT,
                           state TEXT NOT NULL, in_size INTEGER NOT NULL, out_size INTEGER, seconds REAL, status TEXT);
        CREATE INDEX jobs_finished ON jobs(finished);
        """,
        // v2 (1.0.7): bereits komprimierte Dateien – der Scan überspringt sie ohne ffprobe
        """
        CREATE TABLE known_files (path TEXT PRIMARY KEY COLLATE NOCASE, size INTEGER NOT NULL, mtime INTEGER NOT NULL, tag TEXT NOT NULL);
        """,
        // v3 (2.0.0): Server/Client – Benutzer, Anmeldungen, wer hat was ausgelöst
        """
        ALTER TABLE log ADD COLUMN user TEXT;
        CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, hash BLOB NOT NULL, salt BLOB NOT NULL,
                            role TEXT NOT NULL, created TEXT NOT NULL);
        CREATE TABLE sessions (token_hash BLOB PRIMARY KEY, user_id INTEGER NOT NULL, expires TEXT NOT NULL);
        """,
        // v4 (2.7.0): Anmeldung über Active Directory
        """
        ALTER TABLE users ADD COLUMN source TEXT NOT NULL DEFAULT 'local';
        CREATE TABLE directory (id INTEGER PRIMARY KEY CHECK (id = 1), json TEXT NOT NULL);
        """,
    ];

    static SqliteConnection? _con;
    static readonly object Lock = new();
    public static bool IsOpen => _con is not null;

    /// <summary>Öffnet (oder erstellt) die Datenbank und bringt das Schema auf den aktuellen Stand.</summary>
    public static void Open(string? path = null)
    {
        FilePath = path ?? FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var con = new SqliteConnection($"Data Source={FilePath};Pooling=False");
        try
        {
            con.Open();
            Cmd(con, "PRAGMA journal_mode = WAL").ExecuteNonQuery(); // Absturz/Update-Neustart mitten im Schreiben: nichts geht verloren

            var version = Convert.ToInt32(Cmd(con, "PRAGMA user_version").ExecuteScalar());
            if (version < Migrations.Length)
            {
                if (version > 0) // vorhandene Daten vor jeder Schema-Änderung sichern
                {
                    var bak = $"{FilePath}.vor-schema-{version + 1}.bak";
                    File.Delete(bak);
                    Cmd(con, "VACUUM INTO $p", ("$p", bak)).ExecuteNonQuery();
                }
                Transaction(con, () =>
                {
                    for (var v = version; v < Migrations.Length; v++) Cmd(con, Migrations[v]).ExecuteNonQuery();
                    Cmd(con, $"PRAGMA user_version = {Migrations.Length}").ExecuteNonQuery();
                });
            }
        }
        catch
        {
            con.Dispose(); // Datei nie überschreiben – Fehler geht an den Aufrufer (App: Meldung und Ende)
            throw;
        }
        _con = con;
    }

    public static void Close()
    {
        lock (Lock) { _con?.Dispose(); _con = null; }
    }

    /// <summary>Alle Zugriffe laufen hierüber – eine Verbindung, ein Lock (Log, Encoder-Thread und UI teilen sie).</summary>
    public static T Use<T>(Func<SqliteConnection, T> f)
    {
        lock (Lock) return f(_con ?? throw new InvalidOperationException("Datenbank ist nicht geöffnet."));
    }

    public static void Use(Action<SqliteConnection> f) => Use(c => { f(c); return 0; });

    /// <summary>Führt <paramref name="body"/> in einer Transaktion aus: alles oder nichts.</summary>
    public static void Transaction(SqliteConnection c, Action body)
    {
        Cmd(c, "BEGIN").ExecuteNonQuery();
        try { body(); Cmd(c, "COMMIT").ExecuteNonQuery(); }
        catch { Cmd(c, "ROLLBACK").ExecuteNonQuery(); throw; }
    }

    public static SqliteCommand Cmd(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
}

/// <summary>
/// Dateien, die nachweislich den Tag tragen (von uns erzeugt oder per ffprobe geprüft).
/// Gilt nur, solange Größe, Änderungszeit und Tag gleich sind – jede Änderung erzwingt eine neue Prüfung.
/// </summary>
public static class KnownFiles
{
    // ponytail: Tabelle wächst mit jeder Datei und wird nie ausgedünnt; bei Hunderttausenden Dateien Einträge gelöschter Dateien entfernen.
    /// <summary>Trägt den Tag – oder ist als „nicht verkleinerbar“ markiert (<see cref="Encoder.NotCompressed"/>).</summary>
    public static bool IsTagged(string path, (string Key, string Value) tag)
    {
        if (!Db.IsOpen) return false;
        var fi = new FileInfo(path);
        return Db.Use(c => Db.Cmd(c, "SELECT 1 FROM known_files WHERE path = $p AND size = $s AND mtime = $m AND tag IN ($t, $n)",
            ("$p", path), ("$s", fi.Length), ("$m", fi.LastWriteTimeUtc.Ticks), ("$t", $"{tag.Key}={tag.Value}"),
            ("$n", $"{tag.Key}={Encoder.NotCompressed}")).ExecuteScalar() is not null);
    }

    public static void Remember(string path, (string Key, string Value) tag)
    {
        if (!Db.IsOpen) return;
        var fi = new FileInfo(path);
        Db.Use(c => Db.Cmd(c, """
            INSERT INTO known_files (path, size, mtime, tag) VALUES ($p, $s, $m, $t)
            ON CONFLICT (path) DO UPDATE SET size = $s, mtime = $m, tag = $t
            """, ("$p", path), ("$s", fi.Length), ("$m", fi.LastWriteTimeUtc.Ticks), ("$t", $"{tag.Key}={tag.Value}")).ExecuteNonQuery());
    }
}
