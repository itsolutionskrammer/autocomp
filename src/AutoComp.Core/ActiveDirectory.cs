using System.Text.Json;
using static AutoComp.Server.Ldap;

namespace AutoComp.Server;

/// <summary>Einstellungen der AD-Anmeldung. Nur Administratoren sehen sie; das Passwort des Dienstkontos geht nie an Clients.</summary>
/// <param name="AdminGroup">Gruppenname (sAMAccountName oder CN) oder DN. Leer = niemand bekommt so Administratorrechte.</param>
/// <param name="UserGroup">Wie <paramref name="AdminGroup"/>. Leer = nur Administratoren dürfen sich anmelden.</param>
/// <param name="BindPassword">Beim Lesen immer null; beim Speichern null = unverändert.</param>
/// <param name="Fingerprint">SHA-256 des LDAPS-Zertifikats des Domänencontrollers (wie bei den Clients angepinnt).</param>
public record DirectoryConfig(bool Enabled, string Server, int Port, string Domain, string AdminGroup, string UserGroup,
    string BindUser, string? BindPassword, string Fingerprint)
{
    public static readonly DirectoryConfig Empty = new(false, "", 636, "", "", "", "", null, "");
}

/// <param name="Fingerprint">Gesehenes Zertifikat, wenn es (noch) nicht bestätigt ist – der Client fragt dann nach.</param>
public record DirectoryTest(bool Ok, string Message, string? Fingerprint = null);

/// <summary>
/// Anmeldung mit AD-Konten (LDAPS). Wer sich anmelden darf und mit welcher Rolle, entscheiden zwei AD-Gruppen
/// (auch verschachtelt). Ein Dienstkonto prüft angemeldete AD-Benutzer alle 15 Minuten – wer aus den Gruppen
/// fliegt oder deaktiviert wird, verliert den Zugang.
/// </summary>
public static class ActiveDirectory
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);
    const string InChain = "1.2.840.113556.1.4.1941", BitAnd = "1.2.840.113556.1.4.803", Disabled = "2";
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    // ---------- Einstellungen (Tabelle directory, nicht in Settings: die gehen an alle Clients) ----------

    // ponytail: Dienstkonto-Passwort steht im Klartext in der DB (Linux: nur für den Dienstbenutzer lesbar). DPAPI/Schlüsseldatei, falls nötig.
    public static DirectoryConfig Load() => Db.Use(c => Db.Cmd(c, "SELECT json FROM directory WHERE id = 1").ExecuteScalar()) is string json
        ? JsonSerializer.Deserialize<DirectoryConfig>(json) ?? DirectoryConfig.Empty
        : DirectoryConfig.Empty;

    public static bool Enabled => Db.IsOpen && Load().Enabled;

    /// <summary>Für Clients: ohne Passwort.</summary>
    public static DirectoryConfig ForClient() => Load() with { BindPassword = null };

    /// <summary>Speichert (vorher Verbindungstest, wenn aktiviert). Abschalten beendet alle AD-Anmeldungen.</summary>
    public static async Task<DirectoryConfig> Save(DirectoryConfig config)
    {
        config = Normalize(config);
        if (config.Enabled)
        {
            var test = await Test(config);
            if (!test.Ok) throw new InvalidOperationException(test.Message);
        }
        Db.Use(c => Db.Cmd(c, "INSERT INTO directory (id, json) VALUES (1, $j) ON CONFLICT(id) DO UPDATE SET json = excluded.json",
            ("$j", JsonSerializer.Serialize(config))).ExecuteNonQuery());
        Log.Info(Log.Users, config.Enabled ? $"Active Directory eingerichtet: {config.Server} ({config.Domain})" : "Active Directory ausgeschaltet");
        if (!config.Enabled) Users.EndDirectorySessions();
        return config with { BindPassword = null };
    }

    /// <summary>Fehlendes Passwort aus der gespeicherten Konfiguration, Leerzeichen weg, Standardport.</summary>
    static DirectoryConfig Normalize(DirectoryConfig c) => c with
    {
        Server = c.Server.Trim(), Domain = c.Domain.Trim(), AdminGroup = c.AdminGroup.Trim(), UserGroup = c.UserGroup.Trim(),
        BindUser = c.BindUser.Trim(), Fingerprint = c.Fingerprint.Trim(), Port = c.Port is > 0 and < 65536 ? c.Port : 636,
        BindPassword = string.IsNullOrEmpty(c.BindPassword) ? Load().BindPassword : c.BindPassword,
    };

    // ---------- Verbindungstest ----------

    public static async Task<DirectoryTest> Test(DirectoryConfig config)
    {
        config = Normalize(config);
        if (config.Server.Length == 0 || config.Domain.Length == 0) return new(false, "Domänencontroller und Domäne angeben.");
        if (config.BindUser.Length == 0 || string.IsNullOrEmpty(config.BindPassword)) return new(false, "Dienstkonto und Passwort angeben.");
        if (config.AdminGroup.Length == 0 && config.UserGroup.Length == 0) return new(false, "Mindestens eine Gruppe angeben.");
        try
        {
            using var cts = new CancellationTokenSource(Timeout);
            using var ldap = await Open(config, cts.Token);
            var found = new List<string>();
            foreach (var g in new[] { config.AdminGroup, config.UserGroup }.Where(g => g.Length > 0))
                found.Add(await GroupDn(ldap, config, g, cts.Token) is { } dn ? $"„{g}“ ✓" : throw new InvalidOperationException($"Gruppe „{g}“ nicht gefunden."));
            return new(true, $"Verbunden mit {config.Server} als {config.BindUser}. Gruppen: {string.Join(", ", found)}.");
        }
        catch (UntrustedException ex) { return new(false, ex.Message, ex.Fingerprint); }
        catch (Exception ex) { return new(false, Clean(ex)); }
    }

    // ---------- Anmeldung ----------

    /// <summary>
    /// Prüft Passwort (Bind als Benutzer) und Gruppen (über das Dienstkonto).
    /// </summary>
    /// <returns>(sAMAccountName, Rolle) oder null bei falschem Passwort.</returns>
    /// <exception cref="InvalidOperationException">Kein Mitglied der Gruppen oder AD nicht erreichbar.</exception>
    public static async Task<(string Name, string Role)?> Login(string name, string password)
    {
        var config = Load();
        using var cts = new CancellationTokenSource(Timeout);
        try
        {
            using var ldap = await Connect(config.Server, config.Port, config.Fingerprint, cts.Token);
            if (!await ldap.Bind(Principal(name, config.Domain), password, cts.Token))
            {
                Log.Warn(Log.Users, $"AD-Anmeldung {name} abgelehnt: {BindError(ldap.LastBindError)}");
                return null;
            }
            // Wer hat sich wirklich angemeldet? Der eingegebene Name kann auch „ANDERE\name“ oder ein UPN sein –
            // Gruppen gelten nur für Konten der Domäne des Dienstkontos.
            var me = Account(await ldap.WhoAmI(cts.Token));
            if (!await ldap.Bind(Principal(config.BindUser, config.Domain), config.BindPassword ?? "", cts.Token))
            {
                Log.Warn(Log.Users, $"AD-Dienstkonto {Principal(config.BindUser, config.Domain)}: {BindError(ldap.LastBindError)}");
                throw new InvalidOperationException("Das AD-Dienstkonto von AutoComp kann sich nicht anmelden – bitte einen Administrator informieren.");
            }
            var service = Account(await ldap.WhoAmI(cts.Token));
            if (!me.Domain.Equals(service.Domain, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Nur Konten der Domäne {service.Domain} können sich anmelden.");
            var user = await FindUser(ldap, config, me.Name, cts.Token)
                       ?? throw new InvalidOperationException("Konto im Active Directory nicht gefunden.");
            var role = await RoleOf(ldap, config, user.Dn, cts.Token)
                       ?? throw new InvalidOperationException("Dein Konto ist für AutoComp nicht freigegeben (in keiner der AD-Gruppen).");
            return (user.Get("sAMAccountName") ?? me.Name, role);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            Log.Warn(Log.Users, $"Active Directory nicht erreichbar: {Clean(ex)}");
            throw new InvalidOperationException("Active Directory nicht erreichbar – bitte später erneut versuchen.");
        }
    }

    /// <summary>
    /// Alle 15 Minuten: angemeldete AD-Benutzer noch aktiv und in den Gruppen? Rolle aktualisieren oder abmelden.
    /// Ist das AD nicht erreichbar, bleiben alle angemeldet (sonst sperrt ein DC-Neustart alle aus).
    /// </summary>
    public static async Task Refresh()
    {
        var config = Load();
        if (!config.Enabled) return;
        var users = Users.DirectoryUsersWithSessions();
        if (users.Count == 0) return;
        using var cts = new CancellationTokenSource(Timeout * 4);
        try
        {
            using var ldap = await Open(config, cts.Token);
            foreach (var u in users)
            {
                var entry = await FindUser(ldap, config, u.Name, cts.Token, activeOnly: true);
                var role = entry is null ? null : await RoleOf(ldap, config, entry.Dn, cts.Token);
                if (role is null) Users.EndSessions(u.Id, $"{u.Name}: nicht mehr in den AD-Gruppen oder deaktiviert – abgemeldet");
                else if (role != u.Role) Users.SetDirectoryRole(u.Id, role);
            }
        }
        catch (Exception ex) { Log.Warn(Log.Users, $"AD-Prüfung der angemeldeten Benutzer fehlgeschlagen: {Clean(ex)}"); }
    }

    // ---------- LDAP-Abfragen ----------

    static async Task<Ldap> Open(DirectoryConfig config, CancellationToken ct)
    {
        var ldap = await Connect(config.Server, config.Port, config.Fingerprint, ct);
        try
        {
            var principal = Principal(config.BindUser, config.Domain);
            if (!await ldap.Bind(principal, config.BindPassword ?? "", ct))
                throw new InvalidOperationException($"Dienstkonto „{principal}“: {BindError(ldap.LastBindError)}");
            return ldap;
        }
        catch { ldap.Dispose(); throw; }
    }

    /// <summary>„u:FIRMA\lukas“ → (FIRMA, lukas).</summary>
    public static (string Domain, string Name) Account(string whoAmI)
    {
        var id = whoAmI.StartsWith("u:") ? whoAmI[2..] : whoAmI;
        var i = id.IndexOf('\\');
        return i > 0 && i < id.Length - 1 ? (id[..i], id[(i + 1)..])
            : throw new InvalidOperationException($"Unerwartete Antwort des Domänencontrollers auf „Who am I?“: „{whoAmI}“.");
    }

    /// <param name="sam">sAMAccountName.</param>
    static async Task<Entry?> FindUser(Ldap ldap, DirectoryConfig config, string sam, CancellationToken ct, bool activeOnly = false)
    {
        var filter = Filter.And([Filter.Eq("objectCategory", "person"), Filter.Eq("objectClass", "user"), Filter.Eq("sAMAccountName", sam),
            .. activeOnly ? [Filter.Not(Filter.Rule("userAccountControl", BitAnd, Disabled))] : Array.Empty<Filter>()]);
        var found = await ldap.Search(BaseDn(config.Domain), filter, ["sAMAccountName"], ct);
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>Administrator vor Benutzer; null = in keiner Gruppe. Verschachtelte Gruppen zählen mit.</summary>
    static async Task<string?> RoleOf(Ldap ldap, DirectoryConfig config, string userDn, CancellationToken ct)
    {
        foreach (var (group, role) in new[] { (config.AdminGroup, Roles.Admin), (config.UserGroup, Roles.User) })
        {
            if (group.Length == 0 || await GroupDn(ldap, config, group, ct) is not { } dn) continue;
            var hit = await ldap.Search(BaseDn(config.Domain),
                Filter.And(Filter.Eq("distinguishedName", userDn), Filter.Rule("memberOf", InChain, dn)), ["cn"], ct);
            if (hit.Count > 0) return role;
        }
        return null;
    }

    static async Task<string?> GroupDn(Ldap ldap, DirectoryConfig config, string group, CancellationToken ct)
    {
        if (group.Contains('=')) return group; // schon ein DN
        var found = await ldap.Search(BaseDn(config.Domain),
            Filter.And(Filter.Eq("objectClass", "group"), Filter.Or(Filter.Eq("sAMAccountName", group), Filter.Eq("cn", group))), ["cn"], ct);
        return found.Count == 1 ? found[0].Dn : null;
    }

    /// <summary>„lukas“ → „lukas@firma.local“; „FIRMA\lukas“ und „lukas@…“ bleiben, wie sie sind (AD versteht beide).</summary>
    public static string Principal(string name, string domain) =>
        name.Contains('@') || name.Contains('\\') ? name : $"{name}@{domain}";

    /// <summary>
    /// Grund eines abgelehnten Binds auf Deutsch. AD hängt ihn als „data 52e“ o.ä. an die Meldung
    /// (Win32-Fehlercodes, siehe „LDAP error 49 data codes“).
    /// </summary>
    public static string BindError(string diagnostic)
    {
        var m = System.Text.RegularExpressions.Regex.Match(diagnostic, @"data ([0-9a-fA-F]+)");
        return (m.Success ? m.Groups[1].Value.ToLowerInvariant() : "") switch
        {
            "525" => "Konto nicht gefunden – Name und Domäne prüfen (Name ohne Domäne, Domäne als DNS-Name wie firma.local, oder DOMÄNE\\name).",
            "52e" => "Name oder Passwort falsch (Domäne als DNS-Name wie firma.local, oder DOMÄNE\\name versuchen).",
            "530" => "Anmeldung zu dieser Uhrzeit nicht erlaubt (Anmeldezeiten des Kontos).",
            "531" => "Anmeldung von diesem Rechner nicht erlaubt (Konto auf bestimmte Arbeitsstationen beschränkt).",
            "532" => "Passwort abgelaufen.",
            "533" => "Konto deaktiviert.",
            "568" => "Zu viele Gruppenmitgliedschaften (Token zu groß).",
            "701" => "Konto abgelaufen.",
            "773" => "Passwort muss bei der nächsten Anmeldung geändert werden – einmal an einem PC anmelden und ändern.",
            "775" => "Konto gesperrt (zu viele Fehlversuche).",
            _ when diagnostic == "kein Passwort" => "Kein Passwort angegeben.",
            _ => "Name oder Passwort falsch" + (diagnostic.Length > 0 ? $" ({diagnostic.Trim()})." : "."),
        };
    }

    /// <summary>„firma.local“ → „DC=firma,DC=local“.</summary>
    public static string BaseDn(string domain) => string.Join(",", domain.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(p => "DC=" + p));

    static string Clean(Exception ex) => ex switch
    {
        System.Net.Sockets.SocketException s => $"{s.Message} – Name/IP und Port prüfen (LDAPS: 636).",
        OperationCanceledException => "Zeitüberschreitung – Domänencontroller antwortet nicht.",
        IOException => "Verbindung abgebrochen – bietet der Domänencontroller LDAPS (Port 636) an?",
        _ => ex.Message,
    };
}
