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

/// <summary>Gerade genug LDAP-Server: Bind, Who am I, Suche mit Filterauswertung (verschachtelte Gruppen, Bitmaske).</summary>
public sealed class FakeDc : IDisposable
{
    public sealed class User(string sam, string password, string domain = "FIRMA", params string[] memberOf)
    {
        public string Sam = sam, Password = password, Domain = domain;
        public string[] MemberOf = memberOf; // schon „aufgelöst“ (alle Ebenen)
        public bool Disabled, Locked;
        public string Dn => $"CN={Sam},OU=Leute,DC=firma,DC=local";
    }

    const string Admins = "CN=AutoComp-Admins,OU=Gruppen,DC=firma,DC=local", Benutzer = "CN=AutoComp-Benutzer,OU=Gruppen,DC=firma,DC=local",
        It = "CN=IT,OU=Gruppen,DC=firma,DC=local";

    public readonly Dictionary<string, User> Users = new(StringComparer.OrdinalIgnoreCase)
    {
        ["lukas"] = new("lukas", "pw-lukas", "FIRMA", It, Admins),
        ["bea"] = new("bea", "pw-bea", "FIRMA", Benutzer),
        ["carl"] = new("carl", "pw-carl"),
        ["svc"] = new("svc", "svcpass"),
    };
    readonly User _foreign = new("lukas", "pw-x", "ANDERE", Admins);
    readonly string[] _groups = [Admins, Benutzer, It];

    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly X509Certificate2 _cert;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Fingerprint => Protocol.Fingerprint(_cert);

    public FakeDc()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=dc.firma.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var c = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        _cert = X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pfx), null);
        _listener.Start();
        _ = Accept();
    }

    async Task Accept()
    {
        while (true)
        {
            TcpClient tcp;
            try { tcp = await _listener.AcceptTcpClientAsync(); }
            catch { return; }
            _ = Serve(tcp);
        }
    }

    async Task Serve(TcpClient tcp)
    {
        using var conn = tcp;
        try
        {
            using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsServerAsync(_cert);
            User? bound = null;
            while (true)
            {
                var msg = await Read(ssl);
                if (msg is null) return;
                var seq = new AsnReader(msg, AsnEncodingRules.BER).ReadSequence();
                var id = (int)seq.ReadInteger();
                var op = seq.ReadEncodedValue();
                var tag = Asn1Tag.Decode(op.Span, out _);
                var r = new AsnReader(op, AsnEncodingRules.BER);
                switch (tag.TagValue)
                {
                    case 0: // Bind
                        var b = r.ReadSequence(tag);
                        b.ReadInteger();
                        var name = Encoding.UTF8.GetString(b.ReadOctetString());
                        var pw = Encoding.UTF8.GetString(b.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0)));
                        bound = Find(name);
                        var ok = bound is not null && pw.Length > 0 && bound.Password == pw && !bound.Locked;
                        if (!ok) bound = null;
                        // wie AD: Grund als „data 52e“ (falsches Passwort) bzw. „data 775“ (gesperrt) in der Meldung
                        await Send(ssl, id, 1, ok ? 0 : 49, message: Find(name) is { Locked: true }
                            ? "80090308: LdapErr: DSID-0C09044E, comment: AcceptSecurityContext error, data 775, v4563"
                            : "80090308: LdapErr: DSID-0C09044E, comment: AcceptSecurityContext error, data 52e, v4563");
                        break;
                    case 23: // Who am I
                        await Send(ssl, id, 24, 0, w => w.WriteOctetString(Encoding.UTF8.GetBytes($"u:{bound!.Domain}\\{bound.Sam}"), new Asn1Tag(TagClass.ContextSpecific, 11)));
                        break;
                    case 3: // Suche
                        var s = r.ReadSequence(tag);
                        s.ReadOctetString(); s.ReadEnumeratedBytes(); s.ReadEnumeratedBytes(); s.ReadInteger(); s.ReadInteger(); s.ReadBoolean();
                        var filter = s.ReadEncodedValue();
                        if (bound?.Sam != "svc") { await Send(ssl, id, 5, 50); break; } // nur das Dienstkonto darf suchen
                        foreach (var obj in Objects().Where(o => Match(filter, o)))
                            await SendEntry(ssl, id, obj["distinguishedName"][0], obj);
                        await Send(ssl, id, 5, 0);
                        break;
                    case 2: return; // Unbind
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    User? Find(string principal)
    {
        var i = principal.IndexOf('\\');
        if (i > 0) return principal[..i].Equals("ANDERE", StringComparison.OrdinalIgnoreCase) ? _foreign
            : principal[..i].Equals("FIRMA", StringComparison.OrdinalIgnoreCase) && Users.TryGetValue(principal[(i + 1)..], out var u1) ? u1 : null;
        var at = principal.IndexOf('@');
        return at > 0 && principal[(at + 1)..].Equals("firma.local", StringComparison.OrdinalIgnoreCase)
               && Users.TryGetValue(principal[..at], out var u2) ? u2 : null;
    }

    IEnumerable<Dictionary<string, string[]>> Objects() =>
        Users.Values.Select(u => new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["distinguishedName"] = [u.Dn], ["sAMAccountName"] = [u.Sam], ["objectClass"] = ["top", "person", "user"],
            ["objectCategory"] = ["person"], ["memberOf"] = u.MemberOf, ["userAccountControl"] = [u.Disabled ? "514" : "512"],
            ["userPrincipalName"] = [$"{u.Sam}@firma.local"],
        }).Concat(_groups.Select(g => new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["distinguishedName"] = [g], ["objectClass"] = ["top", "group"], ["cn"] = [g[3..g.IndexOf(',')]],
            ["sAMAccountName"] = [g[3..g.IndexOf(',')]],
        }));

    static bool Match(ReadOnlyMemory<byte> f, Dictionary<string, string[]> o)
    {
        var tag = Asn1Tag.Decode(f.Span, out _);
        var r = new AsnReader(f, AsnEncodingRules.BER);
        switch (tag.TagValue)
        {
            case 0 or 1:
                var set = r.ReadSetOf(tag);
                var parts = new List<bool>();
                while (set.HasData) parts.Add(Match(set.ReadEncodedValue(), o));
                return tag.TagValue == 0 ? parts.All(x => x) : parts.Any(x => x);
            case 2:
                return !Match(r.ReadSequence(tag).ReadEncodedValue(), o);
            case 3:
                var eq = r.ReadSequence(tag);
                var (a, v) = (Encoding.UTF8.GetString(eq.ReadOctetString()), Encoding.UTF8.GetString(eq.ReadOctetString()));
                return o.TryGetValue(a, out var vals) && vals.Any(x => x.Equals(v, StringComparison.OrdinalIgnoreCase));
            case 9:
                var ex = r.ReadSequence(tag);
                var rule = Encoding.UTF8.GetString(ex.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 1)));
                var attr = Encoding.UTF8.GetString(ex.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 2)));
                var value = Encoding.UTF8.GetString(ex.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 3)));
                if (!o.TryGetValue(attr, out var have)) return false;
                return rule switch
                {
                    "1.2.840.113556.1.4.1941" => have.Contains(value, StringComparer.OrdinalIgnoreCase),
                    "1.2.840.113556.1.4.803" => have.Any(h => (long.Parse(h) & long.Parse(value)) != 0),
                    _ => false,
                };
            default: throw new NotSupportedException("Filter " + tag);
        }
    }

    static async Task<byte[]?> Read(Stream s)
    {
        var head = new byte[2];
        try { await s.ReadExactlyAsync(head); } catch (EndOfStreamException) { return null; }
        var len = (int)head[1];
        var extra = Array.Empty<byte>();
        if ((len & 0x80) != 0) { extra = new byte[len & 0x7F]; await s.ReadExactlyAsync(extra); len = extra.Aggregate(0, (a, b) => a << 8 | b); }
        var all = new byte[2 + extra.Length + len];
        head.CopyTo(all, 0); extra.CopyTo(all, 2);
        await s.ReadExactlyAsync(all.AsMemory(2 + extra.Length));
        return all;
    }

    static async Task Send(Stream s, int id, int app, int code, Action<AsnWriter>? more = null, string message = "Fehler")
    {
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence())
        {
            w.WriteInteger(id);
            using (w.PushSequence(new Asn1Tag(TagClass.Application, app, true)))
            {
                w.WriteEnumeratedValue((AsnEncodingRules)code); // beliebiges Enum genügt als Zahl
                w.WriteOctetString([]);
                w.WriteOctetString(Encoding.UTF8.GetBytes(code == 0 ? "" : message));
                more?.Invoke(w);
            }
        }
        await s.WriteAsync(w.Encode());
    }

    static async Task SendEntry(Stream s, int id, string dn, Dictionary<string, string[]> attrs)
    {
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence())
        {
            w.WriteInteger(id);
            using (w.PushSequence(new Asn1Tag(TagClass.Application, 4, true)))
            {
                w.WriteOctetString(Encoding.UTF8.GetBytes(dn));
                using (w.PushSequence())
                    foreach (var (k, vals) in attrs)
                        using (w.PushSequence())
                        {
                            w.WriteOctetString(Encoding.UTF8.GetBytes(k));
                            using (w.PushSetOf()) foreach (var v in vals) w.WriteOctetString(Encoding.UTF8.GetBytes(v));
                        }
            }
        }
        await s.WriteAsync(w.Encode());
    }

    public void Dispose() => _listener.Stop();
}
