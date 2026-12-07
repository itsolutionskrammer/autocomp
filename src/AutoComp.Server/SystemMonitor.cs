namespace AutoComp.Server;

/// <summary>
/// Auslastung des Servers für die Seite „Auslastung“: alle 5 s aus /proc gelesen, die letzte Stunde im Speicher.
/// Nur Linux – der Windows-Server liefert einen Hinweis statt Werten.
/// </summary>
sealed class SystemMonitor
{
    readonly Queue<MetricSample> _samples = new();
    long _memoryTotal;

    public void Start()
    {
        if (OperatingSystem.IsLinux()) _ = Run();
    }

    public MetricsDto Snapshot(IEnumerable<string> paths)
    {
        if (!OperatingSystem.IsLinux()) return new([], 0, Environment.ProcessorCount, [], "Die Auslastung zeigt nur ein Linux-Server.");
        lock (_samples) return new([.. _samples], _memoryTotal, Environment.ProcessorCount, Disks(paths), null);
    }

    async Task Run()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(MetricsDto.IntervalSeconds));
        Raw? prev = null;
        do
        {
            try
            {
                var cur = Read();
                if (prev is not null)
                {
                    var sample = Sample(prev, cur, MetricsDto.IntervalSeconds, Temperature());
                    lock (_samples)
                    {
                        _samples.Enqueue(sample);
                        if (_samples.Count > MetricsDto.Keep) _samples.Dequeue();
                        _memoryTotal = cur.MemTotal;
                    }
                }
                prev = cur;
            }
            catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
            {
                Log.Detail(Log.App, "Auslastung nicht lesbar: " + ex.Message);
                prev = null;
            }
        } while (await timer.WaitForNextTickAsync());
    }

    static List<DiskInfo> Disks(IEnumerable<string> paths) => paths.Distinct().Select(p =>
    {
        try
        {
            var d = new DriveInfo(p); // Unix: statvfs auf genau diesen Pfad – liefert die Werte seiner Einbindung
            return new DiskInfo(p, d.TotalSize, d.AvailableFreeSpace);
        }
        catch (Exception) { return null; } // Freigabe gerade nicht erreichbar
    }).OfType<DiskInfo>().ToList();

    // ---------- /proc lesen (reine Funktionen getestet) ----------

    internal record Raw(long CpuTotal, long CpuIdle, long MemTotal, long MemAvailable, long NetIn, long NetOut);

    static Raw Read() => Parse(File.ReadAllText("/proc/stat"), File.ReadAllText("/proc/meminfo"), File.ReadAllText("/proc/net/dev"));

    internal static Raw Parse(string stat, string meminfo, string netdev)
    {
        // „cpu  user nice system idle iowait irq softirq steal …“ (Ticks seit Start)
        var cpu = stat.Split('\n')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(long.Parse).ToArray();
        long Mem(string key) => long.Parse(meminfo.Split('\n').First(l => l.StartsWith(key + ":"))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
        long rx = 0, tx = 0;
        foreach (var line in netdev.Split('\n').Skip(2)) // „ eth0: rxBytes … (8 Felder) txBytes …“
        {
            var i = line.IndexOf(':');
            if (i < 0 || line[..i].Trim() == "lo") continue;
            var f = line[(i + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            rx += long.Parse(f[0]);
            tx += long.Parse(f[8]);
        }
        return new(cpu.Sum(), cpu[3] + cpu[4], Mem("MemTotal"), Mem("MemAvailable"), rx, tx);
    }

    internal static MetricSample Sample(Raw a, Raw b, double seconds, double? temp)
    {
        var total = b.CpuTotal - a.CpuTotal;
        var cpu = total > 0 ? 100.0 * (total - (b.CpuIdle - a.CpuIdle)) / total : 0;
        var mem = b.MemTotal > 0 ? 100.0 * (b.MemTotal - b.MemAvailable) / b.MemTotal : 0;
        // Zähler können beim Neuverbinden einer Karte zurückspringen
        return new(DateTime.Now, Math.Round(cpu, 1), Math.Round(mem, 1),
            Math.Max(0, b.NetIn - a.NetIn) / seconds, Math.Max(0, b.NetOut - a.NetOut) / seconds, temp);
    }

    /// <summary>CPU-Paket (Intel: x86_pkg_temp), sonst die höchste gemeldete Temperatur.</summary>
    static double? Temperature()
    {
        var zones = Directory.Exists("/sys/class/thermal") ? Directory.GetDirectories("/sys/class/thermal", "thermal_zone*") : [];
        var temps = zones.Select(z =>
        {
            try { return (Type: File.ReadAllText(Path.Combine(z, "type")).Trim(), C: long.Parse(File.ReadAllText(Path.Combine(z, "temp")).Trim()) / 1000.0); }
            catch (Exception) { return (Type: "", C: double.NaN); }
        }).Where(t => !double.IsNaN(t.C) && t.C > 0).ToList();
        if (temps.Count == 0) return null;
        return temps.FirstOrDefault(t => t.Type == "x86_pkg_temp").C is var pkg and > 0 ? pkg : temps.Max(t => t.C);
    }
}
