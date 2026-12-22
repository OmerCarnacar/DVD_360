using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Dvd360.Core.Video;

public enum AudioFormat { Mp3, Flac, Wav }

public enum VideoQuality
{
    /// <summary>Same resolution, cleaned up (deinterlace + light denoise).</summary>
    Original,
    /// <summary>Upscaled to 720p with denoise and sharpening.</summary>
    Hd720,
    /// <summary>Upscaled to 1080p with stronger cleanup and sharpening.</summary>
    FullHd1080,
}

public sealed class VideoJob
{
    public required string Input { get; init; }
    public required string Output { get; init; }
    public VideoQuality Quality { get; init; } = VideoQuality.Hd720;
    /// <summary>H.265 makes files about half the size; H.264 plays everywhere.</summary>
    public bool UseHevc { get; init; }
}

/// <summary>Turns old VCD/DVD video (MPEG-1/2) into a modern, upscaled MP4 using FFmpeg.</summary>
public static partial class VideoConverter
{
    public const string FfmpegDownloadUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    /// <summary>
    /// The folder the program file is in. Not AppContext.BaseDirectory: for the single-file DVD360.exe that is the
    /// temporary folder it unpacks itself into.
    /// </summary>
    public static string ProgramFolder => Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    /// <summary>Set by the app in portable mode, so FFmpeg lives next to the program.</summary>
    public static string? ToolsFolderOverride { get; set; }

    public static string ToolsFolder => ToolsFolderOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DVD360", "ffmpeg");

    /// <summary>Finds ffmpeg.exe next to the program, in our tools folder, or on PATH.</summary>
    public static string? FindFfmpeg()
    {
        var candidates = new List<string>
        {
            Path.Combine(ProgramFolder, "ffmpeg.exe"),
            Path.Combine(ToolsFolder, "ffmpeg.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir.Trim(), "ffmpeg.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Downloads a static FFmpeg build into the user's tools folder.</summary>
    public static async Task<string> DownloadFfmpegAsync(IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsFolder);
        string zip = Path.Combine(ToolsFolder, "ffmpeg.zip");
        using (var http = new HttpClient())
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DVD360/1.0");
            using var resp = await http.GetAsync(FfmpegDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            long? total = resp.Content.Headers.ContentLength;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(zip);
            var buf = new byte[1 << 16];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (total > 0) progress?.Report((double)done / total.Value);
            }
        }
        Unpack(zip, ToolsFolder);
        File.Delete(zip);
        return Path.Combine(ToolsFolder, "ffmpeg.exe");
    }

    internal static void Unpack(string zip, string folder)
    {
        using var archive = ZipFile.OpenRead(zip);
        foreach (var e in archive.Entries.Where(e => e.Name is "ffmpeg.exe" or "ffprobe.exe"))
        {
            // under another name until it is complete: a half-unpacked ffmpeg.exe would count as installed for ever
            string target = Path.Combine(folder, e.Name), part = target + ".part";
            try
            {
                e.ExtractToFile(part, overwrite: true);
                File.Move(part, target, overwrite: true);
            }
            catch
            {
                try { File.Delete(part); } catch { }
                throw;
            }
        }
    }

    /// <summary>The FFmpeg filter chain for a quality level.</summary>
    public static string BuildFilter(VideoQuality q)
    {
        // 1) bwdif: modern motion-adaptive deinterlacer (only touches interlaced frames)
        // 2) fix non-square VCD/DVD pixels so the picture has the right shape
        // 3) denoise: hqdn3d (fast) / nlmeans (best, slower)
        // 4) lanczos upscale + unsharp to bring back edges
        var f = new List<string> { "bwdif=mode=send_frame:parity=auto:deint=interlaced", "scale=trunc(ih*dar/2)*2:ih:flags=lanczos", "setsar=1" };
        switch (q)
        {
            case VideoQuality.Original:
                f.Add("hqdn3d=1.5:1.5:4:4");
                break;
            case VideoQuality.Hd720:
                f.Add("hqdn3d=2:1.5:5:5");
                f.Add("scale=-2:720:flags=lanczos");
                f.Add("unsharp=5:5:0.7:3:3:0.0");
                break;
            case VideoQuality.FullHd1080:
                f.Add("nlmeans=s=2.5:p=5:r=11");
                f.Add("scale=-2:1080:flags=lanczos");
                f.Add("unsharp=7:7:0.8:3:3:0.0");
                break;
        }
        f.Add("format=yuv420p");
        return string.Join(",", f);
    }

    public static IReadOnlyList<string> BuildArguments(VideoJob job)
    {
        var a = new List<string>
        {
            "-hide_banner", "-y", "-nostdin",
            // tolerate the damage that bad sectors leave in the stream
            "-fflags", "+genpts+discardcorrupt", "-err_detect", "ignore_err",
            // a rescued file may start with unread (zeroed) sectors: look far ahead for the first real packets
            "-probesize", "200M", "-analyzeduration", "200M",
        };
        // VCD/DVD video is an MPEG program stream; say so, because the zeroed start defeats format detection
        if (Path.GetExtension(job.Input).ToLowerInvariant() is ".mpg" or ".mpeg" or ".dat" or ".vob")
            a.AddRange(["-f", "mpeg"]);
        a.AddRange(
        [
            "-i", job.Input,
            // only the first video and audio track: damaged sectors can look like extra bogus streams
            "-map", "0:v:0", "-map", "0:a:0?",
            "-vf", BuildFilter(job.Quality),
        ]);
        if (job.UseHevc) a.AddRange(["-c:v", "libx265", "-preset", "slow", "-crf", "20", "-tag:v", "hvc1"]);
        else a.AddRange(["-c:v", "libx264", "-preset", "slow", "-crf", "18", "-profile:v", "high"]);
        a.AddRange(["-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-movflags", "+faststart", "-progress", "pipe:1", "-nostats", job.Output]);
        return a;
    }

    /// <summary>Runs the conversion. Progress is 0..1.</summary>
    public static async Task ConvertAsync(string ffmpeg, VideoJob job, IProgress<double>? progress, Action<string>? log, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in BuildArguments(job)) psi.ArgumentList.Add(arg);
        using var p = new Process { StartInfo = psi };
        var started = DateTime.UtcNow.AddSeconds(-2); // some file systems round times
        double duration = 0;
        var errTail = new Queue<string>();
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            var m = DurationRegex().Match(e.Data);
            if (m.Success && duration == 0)
                duration = Seconds(m);
            lock (errTail) { errTail.Enqueue(e.Data); if (errTail.Count > 15) errTail.Dequeue(); }
        };
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null || duration <= 0) return;
            if (e.Data.StartsWith("out_time_us=") && long.TryParse(e.Data.AsSpan(12), out long us))
                progress?.Report(Math.Clamp(us / 1e6 / duration, 0, 1));
        };
        p.Start();
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        using (ct.Register(() => { try { p.Kill(true); } catch { } }))
            await p.WaitForExitAsync(CancellationToken.None);
        if (ct.IsCancellationRequested || p.ExitCode != 0) DeletePartial(job.Output, started); // half a video only confuses
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0)
        {
            string tail;
            lock (errTail) tail = string.Join(Environment.NewLine, errTail);
            log?.Invoke(tail);
            throw new IOException($"FFmpeg failed (exit code {p.ExitCode}).");
        }
        progress?.Report(1);
    }

    public static string Extension(AudioFormat f) => f switch { AudioFormat.Mp3 => ".mp3", AudioFormat.Flac => ".flac", _ => ".wav" };

    public static IReadOnlyList<string> BuildAudioArguments(string input, string output, AudioFormat format)
    {
        var a = new List<string> { "-hide_banner", "-y", "-nostdin", "-fflags", "+genpts+discardcorrupt", "-err_detect", "ignore_err", "-probesize", "200M", "-analyzeduration", "200M" };
        if (Path.GetExtension(input).ToLowerInvariant() is ".mpg" or ".mpeg" or ".dat" or ".vob") a.AddRange(["-f", "mpeg"]);
        a.AddRange(["-i", input, "-vn", "-map", "0:a:0"]);
        a.AddRange(format switch
        {
            AudioFormat.Mp3 => ["-c:a", "libmp3lame", "-q:a", "0"],            // VBR, ~245 kbit/s
            AudioFormat.Flac => ["-c:a", "flac", "-compression_level", "8"],     // lossless
            _ => ["-c:a", "pcm_s16le"],
        });
        a.Add(output);
        return a;
    }

    /// <summary>Saves only the sound of a video, or converts a WAV, to MP3 / FLAC / WAV.</summary>
    public static async Task ConvertAudioAsync(string ffmpeg, string input, string output, AudioFormat format, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in BuildAudioArguments(input, output, format)) psi.ArgumentList.Add(arg);
        var started = DateTime.UtcNow.AddSeconds(-2);
        using var p = Process.Start(psi)!;
        _ = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using (ct.Register(() => { try { p.Kill(true); } catch { } }))
            await p.WaitForExitAsync(CancellationToken.None);
        if (ct.IsCancellationRequested || p.ExitCode != 0) DeletePartial(output, started);
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0) throw new IOException($"FFmpeg failed on {Path.GetFileName(input)} (exit code {p.ExitCode}).");
    }

    // ------------------------------------------------------------------ previews

    private static IEnumerable<string> InputArgs(string input)
    {
        yield return "-fflags"; yield return "+genpts+discardcorrupt";
        yield return "-err_detect"; yield return "ignore_err";
        yield return "-probesize"; yield return "200M";
        yield return "-analyzeduration"; yield return "200M";
        if (Path.GetExtension(input).ToLowerInvariant() is ".mpg" or ".mpeg" or ".dat" or ".vob") { yield return "-f"; yield return "mpeg"; }
    }

    private static async Task<(int Exit, string Err)> RunAsync(string ffmpeg, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync(CancellationToken.None);
        _ = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        using (ct.Register(() => { try { p.Kill(true); } catch { } }))
            await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, await err);
    }

    /// <summary>Length of a media file in seconds (0 if unknown).</summary>
    public static async Task<double> GetDurationAsync(string ffmpeg, string input, CancellationToken ct)
    {
        var (_, err) = await RunAsync(ffmpeg, ["-hide_banner", .. InputArgs(input), "-i", input], ct);
        var m = DurationRegex().Match(err);
        return m.Success ? Seconds(m) : 0;
    }

    /// <summary>A quick, small H.264 clip that Windows can play everywhere (for the preview window).</summary>
    public static async Task MakePreviewClipAsync(string ffmpeg, string input, string output, double seconds, CancellationToken ct)
    {
        var (exit, _) = await RunAsync(ffmpeg,
        [
            "-hide_banner", "-y", "-nostdin", .. InputArgs(input), "-i", input, "-t", seconds.ToString(CultureInfo.InvariantCulture),
            "-map", "0:v:0", "-map", "0:a:0?",
            "-vf", "bwdif=mode=send_frame:deint=interlaced,scale=trunc(ih*dar/2)*2:ih,setsar=1,scale=-2:480:flags=bicubic,format=yuv420p",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "24", "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", output,
        ], ct);
        if (exit != 0 || !File.Exists(output)) throw new IOException("Preview clip failed.");
    }

    /// <summary>One frame as PNG (width in pixels, height keeps the picture's shape).</summary>
    public static async Task<bool> ExtractFrameAsync(string ffmpeg, string input, double atSeconds, string outputPng, int width, CancellationToken ct)
    {
        var (exit, _) = await RunAsync(ffmpeg,
        [
            "-hide_banner", "-y", "-nostdin", "-ss", atSeconds.ToString("0.###", CultureInfo.InvariantCulture), .. InputArgs(input), "-i", input,
            "-frames:v", "1", "-vf", $"scale=trunc(ih*dar/2)*2:ih,setsar=1,scale={width}:-2", outputPng,
        ], ct);
        return exit == 0 && File.Exists(outputPng);
    }

    /// <summary>A waveform picture of the sound.</summary>
    public static async Task<bool> WaveformAsync(string ffmpeg, string input, string outputPng, int width, int height, string colorHex, CancellationToken ct)
    {
        var (exit, _) = await RunAsync(ffmpeg,
        [
            "-hide_banner", "-y", "-nostdin", .. InputArgs(input), "-i", input,
            "-filter_complex", $"[0:a:0]aformat=channel_layouts=mono,showwavespic=s={width}x{height}:colors={colorHex}:scale=sqrt", "-frames:v", "1", outputPng,
        ], ct);
        return exit == 0 && File.Exists(outputPng);
    }

    /// <summary>Re-encodes any sound to MP3 so Windows can play it in the preview.</summary>
    public static Task AudioPreviewAsync(string ffmpeg, string input, string outputMp3, CancellationToken ct) =>
        ConvertAudioAsync(ffmpeg, input, outputMp3, AudioFormat.Mp3, ct);

    /// <summary>Not a TimeSpan: broken time stamps in a damaged video can claim more than 24 hours.</summary>
    private static double Seconds(Match m) =>
        int.Parse(m.Groups[1].Value) * 3600.0 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);

    /// <summary>Removes what a failed run wrote, but never a file FFmpeg did not touch (an older result, or the input itself).</summary>
    private static void DeletePartial(string path, DateTime startedUtc)
    {
        try { if (File.Exists(path) && File.GetLastWriteTimeUtc(path) >= startedUtc) File.Delete(path); } catch { }
    }

    [GeneratedRegex(@"Duration:\s*(\d{2,5}):(\d{2}):(\d{2}\.\d{2})")]
    private static partial Regex DurationRegex();

    public static readonly string[] VideoExtensions = [".mpg", ".mpeg", ".dat", ".vob", ".m2v", ".avi", ".wmv", ".mov", ".mkv", ".mp4", ".m2ts", ".mts", ".3gp", ".flv"];
}
