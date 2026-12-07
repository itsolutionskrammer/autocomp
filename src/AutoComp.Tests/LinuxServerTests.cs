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
}
