using System.Formats.Asn1;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AutoComp.Server;

namespace AutoComp.Tests;

/// <summary>AD-Anmeldung gegen einen Mini-Domänencontroller (LDAPS) im Test – wertet die Filter wirklich aus.</summary>
[Collection("Db")]
public class DirectoryTests
{
    [Fact]
    public async Task ActiveDirectory_LoginGroupsPinningAndRevoke()
    {
        using var dc = new FakeDc();
        var dir = Path.Combine(Path.GetTempPath(), "autocomp-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            Db.Open(Path.Combine(dir, "autocomp.db"));
            Users.Create("admin", "geheim123", Roles.Admin);
            var config = new DirectoryConfig(true, "127.0.0.1", dc.Port, "firma.local", "AutoComp-Admins", "AutoComp-Benutzer", "svc", "svcpass", "");

            // Zertifikat erst bestätigen
            var first = await ActiveDirectory.Test(config);
            Assert.False(first.Ok);
            Assert.Equal(dc.Fingerprint, first.Fingerprint);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ActiveDirectory.Save(config));
            config = config with { Fingerprint = dc.Fingerprint };
            Assert.True((await ActiveDirectory.Test(config)).Ok, (await ActiveDirectory.Test(config)).Message);
            Assert.False((await ActiveDirectory.Test(config with { AdminGroup = "Gibtsnicht" })).Ok);
            var wrong = await ActiveDirectory.Test(config with { BindPassword = "falsch" });
            Assert.False(wrong.Ok);
            Assert.StartsWith("Dienstkonto „svc@firma.local“: Name oder Passwort falsch (Domäne als DNS-Name", wrong.Message);
            dc.Users["svc"].Locked = true;
            Assert.Equal("Dienstkonto „svc@firma.local“: Konto gesperrt (zu viele Fehlversuche).", (await ActiveDirectory.Test(config)).Message);
            dc.Users["svc"].Locked = false;
            Assert.Null((await ActiveDirectory.Save(config)).BindPassword); // Passwort geht nie zurück an Clients
            Assert.Equal("svcpass", ActiveDirectory.Load().BindPassword);
            await ActiveDirectory.Save(config with { BindPassword = null }); // leer = gespeichertes behalten
            Assert.Equal("svcpass", ActiveDirectory.Load().BindPassword);

            // Verschachtelte Gruppe: lukas ∈ IT ∈ AutoComp-Admins
            var token = await Users.Login("Lukas", "pw-lukas");
            Assert.NotNull(token);
            var lukas = Users.Validate(token!)!;
            Assert.Equal(("lukas", Roles.Admin, Users.Directory), (lukas.Name, lukas.Role, lukas.Source));
            Assert.NotNull(await Users.Login(@"FIRMA\lukas", "pw-lukas"));
            Assert.Equal(Roles.User, Users.Validate((await Users.Login("bea@firma.local", "pw-bea"))!)!.Role);

            Assert.Null(await Users.Login("lukas", "falsch"));
            Assert.Null(await Users.Login("lukas", ""));                                                     // keine anonyme Anmeldung
            await Assert.ThrowsAsync<InvalidOperationException>(() => Users.Login("carl", "pw-carl"));        // in keiner Gruppe
            await Assert.ThrowsAsync<InvalidOperationException>(() => Users.Login(@"ANDERE\lukas", "pw-x")); // fremde Domäne, gleicher Name
            Assert.NotNull(await Users.Login("admin", "geheim123"));                                        // lokale gehen weiter

            // AD-Benutzer: Rolle/Passwort nicht änderbar, zählen nicht als „letzter Administrator“
            Assert.Throws<InvalidOperationException>(() => Users.Update(lukas.Id, null, Roles.User));
            Assert.Throws<InvalidOperationException>(() => Users.Delete(Users.List().First(u => u.Name == "admin").Id));

            // Prüfung alle 15 min: Gruppe gewechselt → neue Rolle, deaktiviert → abgemeldet
            var ended = new List<long>();
            Users.SessionsEnded += ended.Add;
            dc.Users["lukas"].MemberOf = ["CN=AutoComp-Benutzer,OU=Gruppen,DC=firma,DC=local"];
            await ActiveDirectory.Refresh();
            Assert.Equal(Roles.User, Users.Validate(token!)!.Role);
            dc.Users["lukas"].Disabled = true;
            await ActiveDirectory.Refresh();
            Assert.Null(Users.Validate(token!));
            Assert.Contains(lukas.Id, ended);
            Users.SessionsEnded -= ended.Add;

            // DC weg: Anmeldung meldet es verständlich, angemeldete bleiben
            var bea = (await Users.Login("bea", "pw-bea"))!;
            dc.Dispose();
            await ActiveDirectory.Refresh();
            Assert.NotNull(Users.Validate(bea));
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Users.Login("bea", "pw-bea"));
            Assert.Contains("nicht erreichbar", ex.Message);

            // Ausschalten meldet alle AD-Benutzer ab
            await ActiveDirectory.Save(config with { Enabled = false });
            Assert.Null(Users.Validate(bea));
        }
        finally
        {
            Db.Close();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Helpers()
    {
        Assert.Equal("DC=firma,DC=local", ActiveDirectory.BaseDn("firma.local"));
        Assert.Equal("lukas@firma.local", ActiveDirectory.Principal("lukas", "firma.local"));
        Assert.Equal(@"FIRMA\lukas", ActiveDirectory.Principal(@"FIRMA\lukas", "firma.local"));
        Assert.Equal(("FIRMA", "lukas"), ActiveDirectory.Account(@"u:FIRMA\lukas"));
        Assert.Throws<InvalidOperationException>(() => ActiveDirectory.Account("dn:CN=x"));
        Assert.StartsWith("Passwort muss", ActiveDirectory.BindError("80090308: LdapErr: DSID-0C0903C5, comment: AcceptSecurityContext error, data 773, v4563"));
        Assert.StartsWith("Konto nicht gefunden", ActiveDirectory.BindError("… data 525, v4563"));
        Assert.Equal("Name oder Passwort falsch (seltsam).", ActiveDirectory.BindError("seltsam"));
        Assert.Equal("Kein Passwort angegeben.", ActiveDirectory.BindError("kein Passwort"));
    }
}
