namespace AutoComp.Tests;

public class EncoderTests
{
    [Fact]
    public void OutputName_ReplacesPlaceholdersAndSanitizes()
    {
        var now = new DateTime(2026, 12, 2);
        Assert.Equal("Urlaub_komprimiert", Encoder.OutputName("{name}_komprimiert", @"C:\v\Urlaub.mkv", "P", now));
        Assert.Equal("Urlaub-mkv-2026-12-02-H_265", Encoder.OutputName("{name}-{ext}-{date}-{profile}", @"C:\v\Urlaub.mkv", "H/265", now));
        Assert.Equal("Urlaub", Encoder.OutputName("", @"C:\v\Urlaub.mkv", "P", now));
    }

    [Fact]
    public void Profile_MatchesExtensionsCaseInsensitive()
    {
        var p = new Profile { Extensions = "mp4, .MOV" };
        Assert.True(p.Matches(@"C:\a.MP4"));
        Assert.True(p.Matches(@"C:\a.mov"));
        Assert.False(p.Matches(@"C:\a.mkv"));
        Assert.False(p.Matches(@"C:\noext"));
    }

    [Fact]
    public void Settings_PicksFirstMatchingProfile()
    {
        var s = new Settings();
        s.Profiles.Add(new Profile { Name = "A", Extensions = "mkv" });
        s.Profiles.Add(new Profile { Name = "B", Extensions = "mkv, mp4" });
        Assert.Equal("A", s.ProfileFor("x.mkv")!.Name);
        Assert.Equal("B", s.ProfileFor("x.mp4")!.Name);
        Assert.Null(s.ProfileFor("x.avi"));
    }

    [Fact]
    public void Args_QuotePathsAndSetFormat()
    {
        var hb = new Profile { Engine = Engine.HandBrake, Args = "--preset \"Fast 1080p30\"", OutputExtension = "mkv" };
        Assert.Equal("-i \"C:\\in put.avi\" -o \"D:\\o.mkv\" --preset \"Fast 1080p30\" --format av_mkv",
            Encoder.EncodeArgs(hb, @"C:\in put.avi", @"D:\o.mkv"));

        var ff = new Profile { Engine = Engine.Ffmpeg, Args = "-crf 23" };
        Assert.Equal("-hide_banner -nostdin -y -i \"a.mp4\" -crf 23 -progress pipe:1 -nostats \"b.mp4\"",
            Encoder.EncodeArgs(ff, "a.mp4", "b.mp4"));

        Assert.Contains("-movflags use_metadata_tags", Encoder.TagArgs("a.mp4", "b.mp4", "k", "v"));
        Assert.DoesNotContain("movflags", Encoder.TagArgs("a.mkv", "b.mkv", "k", "v"));
    }

    [Fact]
    public void Progress_Parsing()
    {
        Assert.Equal(45.67, Encoder.ParseHandBrakeProgress("Encoding: task 1 of 1, 45.67 % (120.5 fps, avg 118.2 fps, ETA 00h01m10s)"));
        Assert.Null(Encoder.ParseHandBrakeProgress("[10:00:00] starting job"));
        Assert.Equal(50, Encoder.ParseFfmpegProgress("out_time_us=5000000", 10));
        Assert.Null(Encoder.ParseFfmpegProgress("out_time_us=N/A", 10));
    }

    [Fact]
    public void Tag_Parsing()
    {
        Assert.Equal(("comment", "autocomp"), new Profile { Tag = "comment = autocomp" }.ParsedTag());
        Assert.Null(new Profile { Tag = "" }.ParsedTag());
        Assert.Null(new Profile { Tag = "=x" }.ParsedTag());
    }
}
