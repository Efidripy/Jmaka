using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("Jmaka.Api.Tests")]

namespace Jmaka.Api.Services;

internal static class MediaTools
{
    // Queue admission and removal must agree on whether a source is still available.
    internal static readonly object VideoFileGate = new();

    public static bool HasCommand(string name)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(name, "-version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null) return false;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (process.WaitForExit(5000)) return process.ExitCode == 0;
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        return false;
    }

    public static async Task<double> GetDurationAsync(string path, CancellationToken ct)
    {
        var output = await ProbeAsync(path, ["-show_entries", "format=duration"], ct);
        return double.TryParse(output, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) && double.IsFinite(duration) && duration > 0
            ? duration : 0;
    }

    internal static string AlignAudio(double videoStart, double duration)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(duration);
        var samples = (long)Math.Round(duration * 48000);
        return FormattableString.Invariant($"asetpts=PTS-({videoStart:0.#########})/TB,aresample=48000:async=1:first_pts=0,apad,atrim=end_sample={samples},asetpts=N/SR/TB");
    }

    public static async Task<bool> HasAudioStreamAsync(string path, CancellationToken ct) =>
        await GetAudioTrackCountAsync(path, ct) > 0;

    public static async Task<int> GetAudioTrackCountAsync(string path, CancellationToken ct) =>
        (await GetVideoMetadataAsync(path, ct)).AudioTrackCount;

    public static async Task CopyAudioTrackAsync(string path, int track, Stream output, CancellationToken ct)
    {
        var timing = await ReadVideoTimingAsync(path, ct);
        if (track < 0 || track >= timing.AudioTracks.Count) throw new InvalidDataException("Missing audio track.");
        var audio = timing.AudioTracks[track];
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-nostdin", "-v", "error", "-copyts", "-i", path, "-map", $"0:a:{track}" }
        };
        // Fragmented AAC cannot carry the initial empty edit reliably across players. Only legacy,
        // misaligned tracks need to be decoded. Normalized tracks can be remuxed without re-encoding.
        if (timing.IsAligned(audio))
        {
            startInfo.ArgumentList.Add("-c:a");
            startInfo.ArgumentList.Add("copy");
        }
        else
        {
            var filter = AlignAudio(timing.Start, timing.Duration);
            foreach (var arg in new[] { "-af", filter, "-c:a", "aac", "-b:a", "96k" }) startInfo.ArgumentList.Add(arg);
        }
        foreach (var arg in new[] { "-map_metadata", "-1", "-movflags", "delay_moov+default_base_moof",
            "-frag_duration", "1000000", "-f", "mp4", "pipe:1" }) startInfo.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg unavailable");
        process.BeginErrorReadLine();
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) throw new InvalidDataException("Audio preview failed");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    public static async Task<(double DurationSeconds, int AudioTrackCount)> GetVideoMetadataAsync(string path, CancellationToken ct)
    {
        var timing = await ReadVideoTimingAsync(path, ct);
        return (timing.Duration, timing.AudioTracks.Count);
    }

    internal sealed record VideoTiming(double Start, double Duration, double SeekOffset, long? Frames,
        IReadOnlyList<(double Start, double Duration)> AudioTracks)
    {
        // AAC-LC stores 1024 samples per access unit at the normalized rate.
        public bool IsAligned((double Start, double Duration) track) =>
            Start == 0 && track.Start == 0 && track.Duration > 0 && Math.Abs(track.Duration - Duration) <= 1024d / 48000;
    }

    internal static async Task<VideoTiming> ReadVideoTimingAsync(string path, CancellationToken ct, bool allowMissingDuration = false)
    {
        static double Seconds(JsonElement element, string key) =>
            element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            double.IsFinite(seconds) ? seconds : 0;

        var output = await ProbeAsync(path,
            ["-show_entries", "stream=codec_type,start_time,duration,nb_frames:format=start_time"], ct, "json");
        if (string.IsNullOrEmpty(output)) throw new InvalidDataException("Unable to probe video.");
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Missing streams.");
        JsonElement? video = null;
        var audioTracks = new List<(double Start, double Duration)>();
        foreach (var stream in streams.EnumerateArray())
        {
            if (stream.ValueKind != JsonValueKind.Object || !stream.TryGetProperty("codec_type", out var type) ||
                type.ValueKind != JsonValueKind.String) throw new InvalidDataException("Missing stream type.");
            if (type.ValueEquals("audio")) audioTracks.Add((Seconds(stream, "start_time"), Seconds(stream, "duration")));
            if (type.ValueEquals("video")) video ??= stream;
        }
        // All published inputs and exports are MP4. The container can outlast the picture by minutes.
        if (video is not { } picture) throw new InvalidDataException("Missing video stream.");
        var duration = Seconds(picture, "duration");
        if (duration <= 0 && !allowMissingDuration) throw new InvalidDataException("Missing video duration.");
        var start = Seconds(picture, "start_time");
        var origin = root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object
            ? Seconds(format, "start_time") : 0;
        long? frames = picture.TryGetProperty("nb_frames", out var count) && count.ValueKind == JsonValueKind.String &&
            long.TryParse(count.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        return new(start, duration, Math.Max(0, start - origin), frames, audioTracks);
    }

    private static async Task<string> ProbeAsync(string path, string[] options, CancellationToken ct,
        string format = "default=nokey=1:noprint_wrappers=1")
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new string[] { "-v", "error", "-of", format }) psi.ArgumentList.Add(arg);
        foreach (var arg in options) psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add(path);
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return "";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // History can be read even if the media tools are temporarily unavailable.
            return "";
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(IdleTimeout());
        using var registration = timeout.Token.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        await stderr;
        ct.ThrowIfCancellationRequested();
        return !timeout.IsCancellationRequested && process.ExitCode == 0 ? output.Trim() : "";
    }

    internal static TimeSpan IdleTimeout()
    {
        var maxSeconds = int.TryParse(Environment.GetEnvironmentVariable("JMAKA_FFMPEG_TIMEOUT_SEC"), out var max)
            ? Math.Clamp(max, 60, 7200) : 1800;
        var idleSeconds = int.TryParse(Environment.GetEnvironmentVariable("JMAKA_FFMPEG_IDLE_TIMEOUT_SEC"), out var idle)
            ? idle : 120;
        return TimeSpan.FromSeconds(Math.Clamp(idleSeconds, 15, maxSeconds));
    }

    public static bool SamePath(string? candidate, string path) =>
        !string.IsNullOrEmpty(candidate) && string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(path),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
