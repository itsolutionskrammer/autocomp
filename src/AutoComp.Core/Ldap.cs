using System.Formats.Asn1;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace AutoComp.Server;

/// <summary>
/// Minimaler LDAP-Client (RFC 4511) über TLS: Simple Bind und Suche – mehr braucht die AD-Anmeldung nicht.
/// Eigenbau statt System.DirectoryServices.Protocols: dessen Linux-Variante (libldap) kann kein Zertifikat-Pinning
/// und bräuchte eine native Bibliothek.
/// </summary>
public sealed class Ldap : IDisposable
{
    public record Entry(string Dn, Dictionary<string, List<string>> Attributes)
    {
        public string? Get(string name) => Attributes.TryGetValue(name, out var v) && v.Count > 0 ? v[0] : null;
    }

    /// <summary>Das Zertifikat des Servers passt nicht zum bestätigten Fingerabdruck (oder es ist noch keiner bestätigt).</summary>
    public class UntrustedException(string fingerprint)
        : Exception(fingerprint.Length == 0 ? "Kein Zertifikat vom Domänencontroller erhalten." : "Das Zertifikat des Domänencontrollers ist nicht bestätigt.")
    {
        public string Fingerprint { get; } = fingerprint;
    }

    /// <summary>LDAP-Fehler mit Ergebniscode (49 = falsche Anmeldedaten).</summary>
    public class LdapException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    const int InvalidCredentials = 49;
    static readonly Asn1Tag BindRequest = App(0), BindResponse = App(1), UnbindRequest = new(TagClass.Application, 2, false),
        SearchRequest = App(3), SearchEntry = App(4), SearchDone = App(5);
    static Asn1Tag App(int n) => new(TagClass.Application, n, true);
    static Asn1Tag Ctx(int n, bool constructed = false) => new(TagClass.ContextSpecific, n, constructed);

    readonly TcpClient _tcp;
    readonly SslStream _ssl;
    int _id;

    Ldap(TcpClient tcp, SslStream ssl) => (_tcp, _ssl) = (tcp, ssl);

    /// <param name="fingerprint">Bestätigter SHA-256 des Server-Zertifikats; passt er nicht → <see cref="UntrustedException"/> mit dem gesehenen.</param>
    public static async Task<Ldap> Connect(string host, int port, string fingerprint, CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, ct);
            var seen = "";
            var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
            {
                seen = cert is null ? "" : Protocol.Fingerprint(cert);
                return seen.Length > 0 && seen.Equals(fingerprint, StringComparison.OrdinalIgnoreCase);
            });
            try { await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct); }
            catch (System.Security.Authentication.AuthenticationException) { throw new UntrustedException(seen); }
            return new Ldap(tcp, ssl);
        }
        catch { tcp.Dispose(); throw; }
    }

    /// <summary>Begründung des Domänencontrollers zum letzten abgelehnten Bind (bei AD z.B. „… data 52e …“).</summary>
    public string LastBindError { get; private set; } = "";

    /// <summary>Simple Bind. Abgelehnt (Code 49) → false, Grund in <see cref="LastBindError"/>; andere Fehler werfen.</summary>
    public async Task<bool> Bind(string user, string password, CancellationToken ct)
    {
        // Leeres Passwort wäre bei AD eine anonyme Anmeldung, die „gelingt“ – nie zulassen.
        LastBindError = "";
        if (password.Length == 0) { LastBindError = "kein Passwort"; return false; }
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence(BindRequest))
        {
            w.WriteInteger(3);
            w.WriteOctetString(Encoding.UTF8.GetBytes(user));
            w.WriteOctetString(Encoding.UTF8.GetBytes(password), Ctx(0));
        }
        var (tag, op) = (await Exchange(w, ct)).Single();
        if (tag != BindResponse) throw new LdapException(-1, "Unerwartete Antwort des Domänencontrollers.");
        var (code, message) = Result(op);
        if (code == 0) return true;
        if (code != InvalidCredentials) throw new LdapException(code, $"Domänencontroller: {message} ({code})");
        LastBindError = message;
        return false;
    }

    /// <summary>„Who am I?“ (RFC 4532): wer ist an diese Verbindung gebunden – bei AD „u:DOMÄNE\name“.</summary>
    public async Task<string> WhoAmI(CancellationToken ct)
    {
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence(App(23)))
            w.WriteOctetString("1.3.6.1.4.1.4203.1.11.3"u8, Ctx(0));
        var (_, op) = (await Exchange(w, ct)).Single();
        var r = new AsnReader(op, AsnEncodingRules.BER).ReadSequence(App(24));
        var code = (int)r.ReadEnumeratedValue<ResultCode>();
        r.ReadOctetString();
        var message = Encoding.UTF8.GetString(r.ReadOctetString());
        if (code != 0) throw new LdapException(code, $"Domänencontroller: {message} ({code})");
        while (r.HasData)
        {
            if (r.PeekTag().HasSameClassAndValue(Ctx(11))) return Encoding.UTF8.GetString(r.ReadOctetString(Ctx(11)));
            r.ReadEncodedValue(); // Referral, responseName
        }
        return "";
    }

    /// <summary>Suche im ganzen Unterbaum. <paramref name="filter"/>: siehe <see cref="Filter"/>.</summary>
    public async Task<List<Entry>> Search(string baseDn, Filter filter, string[] attributes, CancellationToken ct)
    {
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence(SearchRequest))
        {
            w.WriteOctetString(Encoding.UTF8.GetBytes(baseDn));
            w.WriteEnumeratedValue(SearchScope.WholeSubtree);
            w.WriteEnumeratedValue(DerefAliases.Never);
            w.WriteInteger(100); // Größenlimit
            w.WriteInteger(15);  // Sekunden
            w.WriteBoolean(false);
            filter.Write(w);
            using (w.PushSequence())
                foreach (var a in attributes) w.WriteOctetString(Encoding.UTF8.GetBytes(a));
        }
        var entries = new List<Entry>();
        foreach (var (tag, op) in await Exchange(w, ct))
        {
            if (tag == SearchDone)
            {
                var (code, message) = Result(op);
                if (code is not (0 or 4)) throw new LdapException(code, $"Suche fehlgeschlagen: {message} ({code})"); // 4 = Größenlimit
            }
            else if (tag == SearchEntry) entries.Add(ReadEntry(op));
            // Verweise (Referrals) auf andere Partitionen werden ignoriert.
        }
        return entries;
    }

    enum SearchScope { WholeSubtree = 2 }
    enum DerefAliases { Never = 0 }

    /// <summary>Sendet eine Anfrage und liest Antworten bis zur abschließenden (Bind-Antwort bzw. SearchResultDone).</summary>
    async Task<List<(Asn1Tag Tag, ReadOnlyMemory<byte> Op)>> Exchange(AsnWriter op, CancellationToken ct)
    {
        var id = ++_id;
        var msg = new AsnWriter(AsnEncodingRules.BER);
        using (msg.PushSequence())
        {
            msg.WriteInteger(id);
            msg.WriteEncodedValue(op.Encode());
        }
        await _ssl.WriteAsync(msg.Encode(), ct);
        var result = new List<(Asn1Tag, ReadOnlyMemory<byte>)>();
        while (true)
        {
            var bytes = await ReadMessage(ct);
            var seq = new AsnReader(bytes, AsnEncodingRules.BER).ReadSequence();
            if (!seq.TryReadInt32(out var got) || got != id) continue; // z.B. „Notice of Disconnection“ (id 0)
            var opBytes = seq.ReadEncodedValue();
            var tag = Asn1Tag.Decode(opBytes.Span, out _);
            result.Add((tag, opBytes));
            if (tag != SearchEntry && tag.TagValue != 19) return result; // 19 = SearchResultReference
        }
    }

    /// <summary>Ein vollständiges BER-Element vom Stream (Tag, Länge, Inhalt).</summary>
    async Task<byte[]> ReadMessage(CancellationToken ct)
    {
        var head = new byte[2];
        await _ssl.ReadExactlyAsync(head, ct);
        long length = head[1];
        var lengthBytes = Array.Empty<byte>();
        if ((head[1] & 0x80) != 0)
        {
            var n = head[1] & 0x7F;
            if (n is 0 or > 4) throw new LdapException(-1, "Ungültige Antwort des Domänencontrollers.");
            lengthBytes = new byte[n];
            await _ssl.ReadExactlyAsync(lengthBytes, ct);
            length = lengthBytes.Aggregate(0L, (a, b) => a << 8 | b);
        }
        if (length > 16 * 1024 * 1024) throw new LdapException(-1, "Antwort des Domänencontrollers zu groß.");
        var all = new byte[2 + lengthBytes.Length + length];
        head.CopyTo(all, 0);
        lengthBytes.CopyTo(all, 2);
        await _ssl.ReadExactlyAsync(all.AsMemory(2 + lengthBytes.Length), ct);
        return all;
    }

    static (int Code, string Message) Result(ReadOnlyMemory<byte> op)
    {
        var r = new AsnReader(op, AsnEncodingRules.BER).ReadSequence(Asn1Tag.Decode(op.Span, out _));
        var code = (int)r.ReadEnumeratedValue<ResultCode>();
        r.ReadOctetString(); // matchedDN
        return (code, Encoding.UTF8.GetString(r.ReadOctetString()).TrimEnd('\0'));
    }

    enum ResultCode { }

    static Entry ReadEntry(ReadOnlyMemory<byte> op)
    {
        var r = new AsnReader(op, AsnEncodingRules.BER).ReadSequence(SearchEntry);
        var dn = Encoding.UTF8.GetString(r.ReadOctetString());
        var attrs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var list = r.ReadSequence();
        while (list.HasData)
        {
            var a = list.ReadSequence();
            var name = Encoding.UTF8.GetString(a.ReadOctetString());
            var values = a.ReadSetOf(skipSortOrderValidation: true);
            var v = new List<string>();
            while (values.HasData) v.Add(Encoding.UTF8.GetString(values.ReadOctetString()));
            attrs[name] = v;
        }
        return new(dn, attrs);
    }

    public void Dispose()
    {
        try
        {
            var w = new AsnWriter(AsnEncodingRules.BER);
            using (w.PushSequence())
            {
                w.WriteInteger(++_id);
                w.WriteNull(UnbindRequest);
            }
            _ssl.Write(w.Encode());
        }
        catch { /* Verbindung schon weg */ }
        _ssl.Dispose();
        _tcp.Dispose();
    }

    /// <summary>LDAP-Suchfilter (nur was die AD-Anmeldung braucht). Werte werden als Bytes übertragen – kein Escaping nötig.</summary>
    public abstract record Filter
    {
        public abstract void Write(AsnWriter w);

        public static Filter And(params Filter[] parts) => new Set(0, parts);
        public static Filter Or(params Filter[] parts) => new Set(1, parts);
        public static Filter Not(Filter f) => new Negate(f);
        public static Filter Eq(string attribute, string value) => new Equal(attribute, value);
        /// <summary>Erweiterte Suche, z.B. Gruppen-Mitgliedschaft über alle Ebenen: <c>memberOf</c> + 1.2.840.113556.1.4.1941.</summary>
        public static Filter Rule(string attribute, string rule, string value) => new Extensible(attribute, rule, value);

        sealed record Set(int Tag, Filter[] Parts) : Filter
        {
            public override void Write(AsnWriter w)
            {
                using (w.PushSetOf(Ctx(Tag, true))) // BER: keine Sortierung
                    foreach (var p in Parts) p.Write(w);
            }
        }

        sealed record Negate(Filter Inner) : Filter
        {
            public override void Write(AsnWriter w)
            {
                // [2] ist EXPLICIT (CHOICE): der innere Filter steht vollständig darin.
                using (w.PushSequence(Ctx(2, true))) Inner.Write(w);
            }
        }

        sealed record Equal(string Attribute, string Value) : Filter
        {
            public override void Write(AsnWriter w)
            {
                using (w.PushSequence(Ctx(3, true)))
                {
                    w.WriteOctetString(Encoding.UTF8.GetBytes(Attribute));
                    w.WriteOctetString(Encoding.UTF8.GetBytes(Value));
                }
            }
        }

        sealed record Extensible(string Attribute, string MatchingRule, string Value) : Filter
        {
            public override void Write(AsnWriter w)
            {
                using (w.PushSequence(Ctx(9, true)))
                {
                    w.WriteOctetString(Encoding.UTF8.GetBytes(MatchingRule), Ctx(1));
                    w.WriteOctetString(Encoding.UTF8.GetBytes(Attribute), Ctx(2));
                    w.WriteOctetString(Encoding.UTF8.GetBytes(Value), Ctx(3));
                }
            }
        }
    }
}
