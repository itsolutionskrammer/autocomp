using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace AutoComp.Server;

public static class Roles
{
    public const string Admin = "Administrator", User = "Benutzer";
}

public record UserInfo(long Id, string Name, string Role, DateTime Created);

/// <summary>AutoComp-eigene Benutzer: PBKDF2-Passwörter, Anmelde-Tokens (in der DB nur als SHA-256), Sperre nach Fehlversuchen.</summary>
public static class Users
{
    const int Iterations = 210_000, MaxFailures = 5;
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromDays(30), LockTime = TimeSpan.FromMinutes(1);

    // ponytail: Sperre nur im Speicher – Neustart des Servers hebt sie auf; reicht für LAN.
    static readonly ConcurrentDictionary<string, (int Failures, DateTime Until)> Failures = new(StringComparer.OrdinalIgnoreCase);

    public static bool Any() => Db.Use(c => Db.Cmd(c, "SELECT 1 FROM users LIMIT 1").ExecuteScalar() is not null);

    public static List<UserInfo> List() => Db.Use(c =>
    {
        using var r = Db.Cmd(c, "SELECT id, name, role, created FROM users ORDER BY name").ExecuteReader();
        var list = new List<UserInfo>();
        while (r.Read()) list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), Db.ParseTime(r.GetString(3))));
        return list;
    });

    public static void Create(string name, string password, string role)
    {
        name = name.Trim();
        Validate(name, password, role);
        var salt = RandomNumberGenerator.GetBytes(16);
        try
        {
            Db.Use(c => Db.Cmd(c, "INSERT INTO users (name, hash, salt, role, created) VALUES ($n, $h, $s, $r, $t)",
                ("$n", name), ("$h", Hash(password, salt)), ("$s", salt), ("$r", role), ("$t", Db.Time(DateTime.Now))).ExecuteNonQuery());
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067) // UNIQUE
        {
            throw new InvalidOperationException($"Benutzer „{name}“ existiert bereits.");
        }
        Log.Info(Log.Users, $"Benutzer angelegt: {name} ({role})");
    }

    /// <summary>Neues Passwort und/oder neue Rolle; beendet alle Anmeldungen des Benutzers bei Passwortänderung.</summary>
    public static void Update(long id, string? password, string role)
    {
        var u = Get(id) ?? throw new InvalidOperationException("Benutzer nicht gefunden.");
        Validate(u.Name, password ?? "--------", role);
        if (u.Role == Roles.Admin && role != Roles.Admin) EnsureOtherAdmin(id);
        Db.Use(c => Db.Transaction(c, () =>
        {
            Db.Cmd(c, "UPDATE users SET role = $r WHERE id = $i", ("$r", role), ("$i", id)).ExecuteNonQuery();
            if (password is null) return;
            var salt = RandomNumberGenerator.GetBytes(16);
            Db.Cmd(c, "UPDATE users SET hash = $h, salt = $s WHERE id = $i", ("$h", Hash(password, salt)), ("$s", salt), ("$i", id)).ExecuteNonQuery();
            Db.Cmd(c, "DELETE FROM sessions WHERE user_id = $i", ("$i", id)).ExecuteNonQuery();
        }));
        if (u.Role != role) Log.Info(Log.Users, $"Benutzer {u.Name}: Rolle „{u.Role}“ → „{role}“");
        if (password is not null) Log.Info(Log.Users, $"Benutzer {u.Name}: Passwort geändert");
    }

    public static void Delete(long id)
    {
        var u = Get(id) ?? throw new InvalidOperationException("Benutzer nicht gefunden.");
        if (u.Role == Roles.Admin) EnsureOtherAdmin(id);
        Db.Use(c => Db.Transaction(c, () =>
        {
            Db.Cmd(c, "DELETE FROM sessions WHERE user_id = $i", ("$i", id)).ExecuteNonQuery();
            Db.Cmd(c, "DELETE FROM users WHERE id = $i", ("$i", id)).ExecuteNonQuery();
        }));
        Log.Info(Log.Users, $"Benutzer gelöscht: {u.Name}");
    }

    /// <summary>Token bei Erfolg, sonst null. Wirft bei Sperre.</summary>
    public static string? Login(string name, string password)
    {
        name = name.Trim();
        if (Failures.TryGetValue(name, out var f) && f.Failures >= MaxFailures && f.Until > DateTime.Now)
            throw new InvalidOperationException("Zu viele Fehlversuche – bitte in einer Minute erneut versuchen.");

        var row = Db.Use(c =>
        {
            using var r = Db.Cmd(c, "SELECT id, hash, salt FROM users WHERE name = $n", ("$n", name)).ExecuteReader();
            return r.Read() ? (Id: r.GetInt64(0), Hash: (byte[])r[1], Salt: (byte[])r[2]) : default;
        });
        // Auch bei unbekanntem Namen hashen: gleiche Antwortzeit, verrät nicht, welche Namen es gibt.
        var ok = CryptographicOperations.FixedTimeEquals(Hash(password, row.Salt ?? new byte[16]), row.Hash ?? new byte[32]) && row.Hash is not null;
        if (!ok)
        {
            Failures.AddOrUpdate(name, _ => (1, DateTime.Now + LockTime), (_, o) => (o.Failures + 1, DateTime.Now + LockTime));
            Log.Warn(Log.Users, $"Anmeldung fehlgeschlagen: {name}");
            return null;
        }
        Failures.TryRemove(name, out _);

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Db.Use(c =>
        {
            Db.Cmd(c, "DELETE FROM sessions WHERE expires < $t", ("$t", Db.Time(DateTime.Now))).ExecuteNonQuery();
            Db.Cmd(c, "INSERT INTO sessions (token_hash, user_id, expires) VALUES ($h, $u, $e)",
                ("$h", TokenHash(token)), ("$u", row.Id), ("$e", Db.Time(DateTime.Now + TokenLifetime))).ExecuteNonQuery();
        });
        Log.Info(Log.Users, $"Angemeldet: {name}");
        return token;
    }

    /// <summary>Benutzer zum Token oder null (abgelaufen/unbekannt). Verlängert die Gültigkeit gleitend.</summary>
    public static UserInfo? Validate(string token) => Db.Use(c =>
    {
        var h = TokenHash(token);
        using var r = Db.Cmd(c, """
            SELECT u.id, u.name, u.role, u.created FROM sessions s JOIN users u ON u.id = s.user_id
            WHERE s.token_hash = $h AND s.expires >= $t
            """, ("$h", h), ("$t", Db.Time(DateTime.Now))).ExecuteReader();
        if (!r.Read()) return null;
        var u = new UserInfo(r.GetInt64(0), r.GetString(1), r.GetString(2), Db.ParseTime(r.GetString(3)));
        r.Close();
        Db.Cmd(c, "UPDATE sessions SET expires = $e WHERE token_hash = $h", ("$e", Db.Time(DateTime.Now + TokenLifetime)), ("$h", h)).ExecuteNonQuery();
        return u;
    });

    public static void Logout(string token) =>
        Db.Use(c => Db.Cmd(c, "DELETE FROM sessions WHERE token_hash = $h", ("$h", TokenHash(token))).ExecuteNonQuery());

    static UserInfo? Get(long id) => List().FirstOrDefault(u => u.Id == id);

    static void EnsureOtherAdmin(long id)
    {
        if (!List().Any(u => u.Id != id && u.Role == Roles.Admin))
            throw new InvalidOperationException("Es muss mindestens ein Administrator bleiben.");
    }

    static void Validate(string name, string password, string role)
    {
        if (name.Length == 0) throw new InvalidOperationException("Name fehlt.");
        if (password.Length < 8) throw new InvalidOperationException("Passwort muss mindestens 8 Zeichen haben.");
        if (role is not (Roles.Admin or Roles.User)) throw new InvalidOperationException("Unbekannte Rolle.");
    }

    static byte[] Hash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);

    static byte[] TokenHash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
