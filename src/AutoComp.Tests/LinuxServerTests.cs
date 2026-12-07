using AutoComp.Server;

namespace AutoComp.Tests;

public class LinuxServerTests
{
    [Fact]
    public void Mounts_TranslateUncToCifsMount()
    {
        const string mounts = """
            /dev/sda1 / ext4 rw,relatime 0 0
            //nas/videos /mnt/videos cifs rw,vers=3.1.1 0 0
            //nas/Meine\040Filme /mnt/filme cifs rw 0 0
            """;
        Assert.Equal("/mnt/videos/Urlaub/a.mkv", Mounts.Translate(@"\\NAS\Videos\Urlaub\a.mkv", mounts));
        Assert.Equal("/mnt/videos", Mounts.Translate(@"\\nas\videos", mounts));
        Assert.Equal("/mnt/filme/b.mp4", Mounts.Translate(@"\\nas\Meine Filme\b.mp4", mounts));
        Assert.Null(Mounts.Translate(@"\\nas\videos2\a.mkv", mounts)); // nur ganze Freigaben
        Assert.Null(Mounts.Translate(@"\\other\videos\a.mkv", mounts));
    }

    [Fact]
    public void SystemMonitor_ParsesProc()
    {
        const string meminfo = """
            MemTotal:        8000000 kB
            MemFree:         1000000 kB
            MemAvailable:    6000000 kB
            """;
        const string netdev = """
            Inter-|   Receive                                                |  Transmit
             face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed
                lo: 999999     100    0    0    0     0          0         0   999999     100    0    0    0     0       0          0
              eth0: {0}     500    0    0    0     0          0         0   {1}     400    0    0    0     0       0          0
            """;
        var a = SystemMonitor.Parse("cpu  100 0 100 700 100 0 0 0 0 0\ncpu0 1 2 3", meminfo, string.Format(netdev, 1_000_000, 2_000_000));
        var b = SystemMonitor.Parse("cpu  200 0 200 1300 100 0 0 0 0 0\ncpu0 1 2 3", meminfo, string.Format(netdev, 6_000_000, 2_500_000));
        Assert.Equal(8_192_000_000, b.MemTotal);
        var s = SystemMonitor.Sample(a, b, 5, 55);
        Assert.Equal(25, s.Cpu);          // 800 Ticks, davon 600 idle
        Assert.Equal(25, s.Memory);       // 2 von 8 GB belegt
        Assert.Equal(1_000_000, s.NetIn);  // 5 MB in 5 s, lo zählt nicht
        Assert.Equal(100_000, s.NetOut);

        var pts = Chart.Points([0, 50, 100], 100, 719, 100);
        Assert.Equal((719.0, 0.0), pts[^1]); // neuester rechts oben (100 %)
        Assert.Equal((717.0, 100.0), pts[0]);
    }

    [Fact]
    public void ServerPath_HandlesWindowsAndLinux()
    {
        Assert.Equal("/mnt", ServerPath.Parent("/mnt/videos/"));
        Assert.Equal("/", ServerPath.Parent("/mnt"));
        Assert.Equal("", ServerPath.Parent("/"));
        Assert.Equal(@"C:\", ServerPath.Parent(@"C:\Videos"));
        Assert.Equal("", ServerPath.Parent(@"C:\"));
        Assert.Equal("", ServerPath.Parent(@"\\nas\videos"));
        Assert.Equal(@"\\nas\videos", ServerPath.Parent(@"\\nas\videos\a"));
        Assert.Equal("a.mkv", ServerPath.FileName("/mnt/videos/a.mkv"));
        Assert.Equal("a.mkv", ServerPath.FileName(@"D:\x\a.mkv"));
        Assert.True(ServerPath.IsProgram("ffmpeg.exe", "ffmpeg"));
        Assert.True(ServerPath.IsProgram("ffmpeg", "ffmpeg"));
        Assert.False(ServerPath.IsProgram("ffprobe", "ffmpeg"));
    }

    [Fact]
    public void WebUi_IsEmbedded()
    {
        foreach (var f in new[] { "index.html", "app.js", "app.css", "signalr.min.js", "icon.png" })
            Assert.NotNull(typeof(ServerHost).Assembly.GetManifestResourceStream("web/" + f));
    }
}
