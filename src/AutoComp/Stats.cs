namespace AutoComp;

public record StatTotals(int Done, int Discarded, int Failed, int Canceled, long Before, long After, double Seconds)
{
    public long Saved => Before - After;
}

public record StatRow(string Name, int Files, long Before, long After)
{
    public string BeforeText => Stats.Size(Before);
    public string AfterText => Stats.Size(After);
    public string SavedText => Stats.Size(Before - After);
    public string RatioText => Before > 0 ? $"{100.0 * After / Before:0} %" : "–";
}

public record JobRow(DateTime Finished, string File, string? Profile, string State, long InSize, long? OutSize, double? Seconds, string? Status)
{
    public string FileName => System.IO.Path.GetFileName(File);
    public string InText => Stats.Size(InSize);
    public string OutText => OutSize is { } o ? Stats.Size(o) : "";
    public string RatioText => OutSize is { } o && InSize > 0 ? $"{100.0 * o / InSize:0} %" : "";
    public string DurationText => Seconds is { } s ? Stats.Duration(s) : "";
}

/// <summary>Jede tatsächlich gestartete Komprimierung landet in der Tabelle jobs – Grundlage der Statistik-Seite.</summary>
public static class Stats
{
    public const string Done = "Fertig", Discarded = "Verworfen", Failed = "Fehler", Canceled = "Abgebrochen";

    /// <summary>Nach jedem neuen Eintrag (vom Encoder-Thread).</summary>
    public static event Action? Changed;

    public static void Record(Job job)
    {
        // Nur was wirklich komprimiert wurde – „schon getaggt“-Treffer bei jedem Ordnerscan würden die Zahlen verfälschen.
        if (!Db.IsOpen || job.EncodeStarted is not { } started) return;
        var state = job.State switch
        {
            JobState.Done => Done, JobState.Skipped => Discarded, JobState.Canceled => Canceled, _ => Failed,
        };
        Db.Use(c => Db.Cmd(c, """
            INSERT INTO jobs (finished, file, profile, engine, state, in_size, out_size, seconds, status)
            VALUES ($f, $file, $p, $e, $s, $in, $out, $sec, $st)
            """,
            ("$f", Db.Time(DateTime.Now)), ("$file", job.Input), ("$p", job.ProfileName), ("$e", job.Engine?.ToString()),
            ("$s", state), ("$in", job.InSize), ("$out", job.OutSize), ("$sec", (DateTime.Now - started).TotalSeconds),
            ("$st", job.Status)).ExecuteNonQuery());
        Changed?.Invoke();
    }

    public static StatTotals Totals(DateTime since) => Db.Use(c =>
    {
        using var r = Db.Cmd(c, $"""
            SELECT COALESCE(SUM(state = '{Done}'), 0), COALESCE(SUM(state = '{Discarded}'), 0),
                   COALESCE(SUM(state = '{Failed}'), 0), COALESCE(SUM(state = '{Canceled}'), 0),
                   COALESCE(SUM(CASE WHEN state = '{Done}' THEN in_size END), 0),
                   COALESCE(SUM(CASE WHEN state = '{Done}' THEN out_size END), 0),
                   COALESCE(SUM(seconds), 0)
            FROM jobs WHERE finished >= $s
            """, ("$s", Db.Time(since))).ExecuteReader();
        r.Read();
        return new StatTotals(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt64(4), r.GetInt64(5), r.GetDouble(6));
    });

    /// <summary>Erfolgreiche Komprimierungen gruppiert nach Profil bzw. Monat (yyyy-MM).</summary>
    public static List<StatRow> ByProfile(DateTime since) => Grouped("COALESCE(profile, '–')", "SUM(in_size) - SUM(out_size) DESC", since);
    public static List<StatRow> ByMonth(DateTime since) => Grouped("substr(finished, 1, 7)", "1 DESC", since);

    static List<StatRow> Grouped(string key, string order, DateTime since) => Db.Use(c =>
    {
        using var r = Db.Cmd(c, $"""
            SELECT {key}, COUNT(*), SUM(in_size), SUM(out_size) FROM jobs
            WHERE state = '{Done}' AND finished >= $s GROUP BY 1 ORDER BY {order}
            """, ("$s", Db.Time(since))).ExecuteReader();
        var list = new List<StatRow>();
        while (r.Read()) list.Add(new(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3)));
        return list;
    });

    public static List<JobRow> Recent(DateTime since, int limit = 500) => Db.Use(c =>
    {
        using var r = Db.Cmd(c, """
            SELECT finished, file, profile, state, in_size, out_size, seconds, status FROM jobs
            WHERE finished >= $s ORDER BY finished DESC, id DESC LIMIT $n
            """, ("$s", Db.Time(since)), ("$n", limit)).ExecuteReader();
        var list = new List<JobRow>();
        while (r.Read())
            list.Add(new(Db.ParseTime(r.GetString(0)), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetInt64(4),
                r.IsDBNull(5) ? null : r.GetInt64(5), r.IsDBNull(6) ? null : r.GetDouble(6), r.IsDBNull(7) ? null : r.GetString(7)));
        return list;
    });

    public static string Size(long bytes) => Math.Abs(bytes) >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.00} GB" : $"{bytes / (double)(1L << 20):0.0} MB";

    public static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes:00} min" : t.TotalMinutes >= 1 ? $"{t.Minutes} min {t.Seconds:00} s" : $"{t.Seconds} s";
    }
}
