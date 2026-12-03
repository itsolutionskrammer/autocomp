using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AutoComp;

/// <summary>Videoformat für die Hardware-Kodierung eines Profils; Aus = Prozessor (Argumente unverändert).</summary>
public enum GpuCodec { Aus, H264, H265, AV1 }

/// <param name="Ffmpeg">Suffix der ffmpeg-Encoder (hevc_nvenc …).</param>
/// <param name="HandBrake">Präfix der HandBrake-Encoder (nvenc_h265 …).</param>
public record GpuVendor(string Name, string Ffmpeg, string HandBrake);

/// <summary>Hardware-Encoder der Grafikkarte auf dem Server – per kurzer Probe-Kodierung ermittelt, also nur, was dort wirklich läuft (auch in Sitzung 0).</summary>
public static partial class Gpu
{
    public static readonly GpuVendor[] Vendors =
        [new("NVIDIA NVENC", "nvenc", "nvenc"), new("Intel Quick Sync", "qsv", "qsv"), new("AMD AMF", "amf", "vce")];

    static readonly ConcurrentDictionary<string, Task<Dictionary<GpuCodec, GpuVendor>>> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Je Format der erste Hersteller, dessen Encoder funktioniert. Einmal pro ffmpeg-Pfad.</summary>
    public static Task<Dictionary<GpuCodec, GpuVendor>> Detect(string ffmpeg) =>
        File.Exists(ffmpeg) ? Cache.GetOrAdd(ffmpeg, f => Task.Run(() => Probe(f))) : Task.FromResult(new Dictionary<GpuCodec, GpuVendor>());

    public static string Describe(Dictionary<GpuCodec, GpuVendor> found) => found.Count == 0
        ? "keine Hardware-Kodierung verfügbar"
        : string.Join(" · ", found.GroupBy(f => f.Value.Name).Select(g => $"{g.Key}: {string.Join(", ", g.Select(f => Label(f.Key)))}"));

    public static string Label(GpuCodec c) => c switch { GpuCodec.H264 => "H.264", GpuCodec.H265 => "H.265", GpuCodec.AV1 => "AV1", _ => "Aus" };

    static async Task<Dictionary<GpuCodec, GpuVendor>> Probe(string ffmpeg)
    {
        var found = new Dictionary<GpuCodec, GpuVendor>();
        foreach (var c in new[] { GpuCodec.H264, GpuCodec.H265, GpuCodec.AV1 })
        foreach (var v in Vendors)
            if (await Works(ffmpeg, FfmpegEncoder(c, v))) { found[c] = v; break; }
        Log.Info(Log.Tools, "Grafikkarte: " + Describe(found));
        return found;
    }

    static async Task<bool> Works(string ffmpeg, string encoder)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(ffmpeg,
                $"-hide_banner -loglevel error -f lavfi -i testsrc2=s=640x360:d=0.2 -c:v {encoder} -f null -")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true })!;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { p.Kill(true); return false; }
            return p.ExitCode == 0;
        }
        catch (Exception) { return false; }
    }

    static string FfmpegEncoder(GpuCodec c, GpuVendor v) => $"{c switch { GpuCodec.H264 => "h264", GpuCodec.H265 => "hevc", _ => "av1" }}_{v.Ffmpeg}";

    // ---------- reine Hilfsfunktion (getestet) ----------

    /// <summary>Profil-Argumente auf den Hardware-Encoder umstellen: Software-Encoder und seine Optionen raus, passender Encoder + Qualität rein.</summary>
    public static string Args(Engine engine, string args, GpuCodec c, GpuVendor v)
    {
        if (engine == Engine.HandBrake)
        {
            var rest = HandBrakeEncoderOpts().Replace(args, "");
            return Squash($"{rest} --encoder {v.HandBrake}_{c switch { GpuCodec.H264 => "h264", GpuCodec.H265 => "h265", _ => "av1" }}");
        }
        var crf = Crf().Match(args);
        var q = crf.Success ? crf.Groups[1].Value : c switch { GpuCodec.H264 => "23", GpuCodec.H265 => "26", _ => "32" };
        var quality = v.Ffmpeg switch
        {
            "nvenc" => $"-rc vbr -cq {q} -b:v 0",
            "qsv" => $"-global_quality {q}",
            _ => $"-rc cqp -qp_i {q} -qp_p {q}",
        };
        return Squash($"-c:v {FfmpegEncoder(c, v)} {quality} {FfmpegEncoderOpts().Replace(args, "")}");
    }

    static string Squash(string s) => Spaces().Replace(s, " ").Trim();

    // Option + Wert (auch in Anführungszeichen); nur ganze Optionen, nicht mitten in Werten.
    [GeneratedRegex(@"(?<!\S)(?:-e|--encoder|--encoder-preset|--encoder-tune|--encoder-profile|--encoder-level|-x|--encopts)(?:=|\s+)(?:""[^""]*""|\S+)")]
    private static partial Regex HandBrakeEncoderOpts();
    [GeneratedRegex(@"(?<!\S)(?:-c:v|-codec:v|-vcodec|-crf|-preset|-tune|-profile:v|-x264-params|-x265-params|-svtav1-params)\s+(?:""[^""]*""|\S+)")]
    private static partial Regex FfmpegEncoderOpts();
    [GeneratedRegex(@"(?<!\S)-crf\s+(\d+(?:\.\d+)?)")]
    private static partial Regex Crf();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
