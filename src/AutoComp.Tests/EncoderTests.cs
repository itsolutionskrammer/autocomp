namespace AutoComp.Tests;

[Collection("Db")]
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

        Assert.Contains("-movflags use_metadata_tags", Encoder.TagArgs("a.mp4", "b.mp4", "meinkey", "v")); // eigener Schlüssel
        Assert.DoesNotContain("movflags", Encoder.TagArgs("a.mp4", "b.mp4", "comment", "v"));             // Explorer: „Kommentare“
        Assert.DoesNotContain("movflags", Encoder.TagArgs("a.mkv", "b.mkv", "meinkey", "v"));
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
    public void Settings_Changes_DescribesEdits()
    {
        var s = new Settings();
        var p = new Profile { Name = "A", Args = "-crf 23" };
        s.Profiles.Add(p);
        Assert.Empty(s.Changes()); // erster Aufruf: nur Ausgangsstand

        p.Args = "-crf 28";
        s.MinSizeMb = 5;
        s.Folders.Add(new WatchFolder { Path = @"D:\in" });
        var changes = s.Changes();
        Assert.Contains("Profil „A“ – Argumente: „-crf 23“ → „-crf 28“", changes);
        Assert.Contains("Mindestgröße (MB): „1“ → „5“", changes);
        Assert.Contains(@"Überwachter Ordner hinzugefügt: D:\in", changes);

        s.Profiles.Remove(p);
        Assert.Equal(["Profil entfernt: A"], s.Changes());
        Assert.Empty(s.Changes()); // nichts geändert → nichts gemeldet
    }

    [Fact]
    public void HandBrakePreset_ParsesNestedFoldersAndFormat()
    {
        const string json = """
            { "PresetList": [
                { "Folder": true, "PresetName": "Meine", "ChildrenArray": [
                    { "PresetName": "Serie H.265", "FileFormat": "av_mkv" },
                    { "PresetName": "Handy", "FileFormat": "av_mp4" } ] },
                { "PresetName": "Ohne Format" } ],
              "VersionMajor": 61 }
            """;
        Assert.Equal(
            [new("Serie H.265", "mkv"), new("Handy", "mp4"), new HandBrakePreset.Entry("Ohne Format", null)],
            HandBrakePreset.Parse(json));
        Assert.Throws<InvalidDataException>(() => HandBrakePreset.Parse("""{ "foo": 1 }"""));
    }

    [Fact]
    public void HandBrakePreset_ArgsUsePresetFileAndDropConflictingPreset()
    {
        var p = new Profile { Engine = Engine.HandBrake, PresetFile = @"C:\p\x.json", PresetName = "Serie H.265", Args = "-q 22", OutputExtension = "mkv" };
        Assert.Equal("-i \"a.mkv\" -o \"b.mkv\" --preset-import-file \"C:\\p\\x.json\" --preset \"Serie H.265\" -q 22 --format av_mkv",
            Encoder.EncodeArgs(p, "a.mkv", "b.mkv"));

        Assert.Equal("--all-audio  -q 20", HandBrakePreset.RemovePresetArgs("--preset \"Fast 1080p30\" --all-audio -Z Fast -q 20"));
        Assert.Equal("--preset-import-file x.json", HandBrakePreset.RemovePresetArgs("--preset-import-file x.json"));
    }

    [Fact]
    public void Db_MigratesOnceAndAggregatesStats()
    {
        var path = Path.Combine(Path.GetTempPath(), $"autocomp-test-{Guid.NewGuid():N}.db");
        try
        {
            Db.Open(path);
            Db.Close();
            Db.Open(path); // erneutes Öffnen (wie nach einem Update): Schema steht, nichts wird neu angelegt

            void Run(JobState state, long inSize, long? outSize) =>
                new Job(@"C:\v\a.mkv") { ProfileName = "P", EncodeStarted = DateTime.Now, InSize = inSize, OutSize = outSize }.Finish(state, "x");
            Run(JobState.Done, 1000, 400);
            Run(JobState.Done, 1000, 600);
            Run(JobState.Skipped, 500, 600); // verworfen: größer als Original
            Run(JobState.Failed, 300, null);
            new Job(@"C:\v\b.mkv").Finish(JobState.Skipped, "Tag vorhanden"); // nie komprimiert → zählt nicht

            var t = Stats.Totals(DateTime.MinValue);
            Assert.Equal((2, 1, 1, 0, 2000L, 1000L), (t.Done, t.Discarded, t.Failed, t.Canceled, t.Before, t.After));
            Assert.Equal([new StatRow("P", 2, 2000, 1000)], Stats.ByProfile(DateTime.MinValue));
            Assert.Equal(4, Stats.Recent(DateTime.MinValue).Count);
            Assert.Empty(Stats.Recent(DateTime.Now.AddMinutes(1)));
            Assert.Equal("Fertig", Stats.Recent(DateTime.MinValue)[^1].State);

            // Bekannte Dateien: nur gültig, solange Datei und Tag unverändert sind
            var video = path + ".mkv";
            File.WriteAllText(video, "a");
            KnownFiles.Remember(video, ("comment", "autocomp"));
            Assert.True(KnownFiles.IsTagged(video, ("comment", "autocomp")));
            Assert.False(KnownFiles.IsTagged(video, ("comment", "anders")));
            File.WriteAllText(video, "geändert");
            Assert.False(KnownFiles.IsTagged(video, ("comment", "autocomp")));
        }
        finally
        {
            Db.Close();
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*")) File.Delete(f);
        }
    }

    [Fact]
    public void Db_NeverOverwritesUnreadableFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"autocomp-test-{Guid.NewGuid():N}.db");
        var junk = Enumerable.Range(0, 4096).Select(i => (byte)(i * 7)).ToArray();
        File.WriteAllBytes(path, junk);
        try
        {
            Assert.ThrowsAny<Exception>(() => Db.Open(path));
            Assert.Equal(junk, File.ReadAllBytes(path));
        }
        finally { Db.Close(); File.Delete(path); }
    }

    [Fact]
    public void Tag_Parsing()
    {
        Assert.Equal(("comment", "autocomp"), new Profile { Tag = "comment = autocomp" }.ParsedTag());
        Assert.Null(new Profile { Tag = "" }.ParsedTag());
        Assert.Null(new Profile { Tag = "=x" }.ParsedTag());
    }
}
