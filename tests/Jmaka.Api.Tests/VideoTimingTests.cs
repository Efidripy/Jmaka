using System.Diagnostics;
using System.Text.Json;
using Jmaka.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Jmaka.Api.Tests;

[Collection("Video storage")]
public sealed class VideoTimingTests : IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("jmaka-timing-");
    private readonly string? _previousRoot = Environment.GetEnvironmentVariable("JMAKA_STORAGE_ROOT");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
    private FfmpegJobQueueService _processing = null!;
    private UploadNormalizeQueueService _uploads = null!;

    private string FilePath(string name) => Path.Combine(_root.FullName, name);

    public async Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable("JMAKA_STORAGE_ROOT", _root.FullName);
        var options = Options.Create(new FfmpegQueueOptions { EnableRamBasedFallback = false });
        _processing = new(NullLogger<FfmpegJobQueueService>.Instance, options, null!, NullLoggerFactory.Instance);
        _uploads = new(NullLogger<UploadNormalizeQueueService>.Instance, NullLoggerFactory.Instance, null!);
        await _processing.StartAsync(default);
        await _uploads.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _processing.StopAsync(default);
            await _uploads.StopAsync(default);
            _processing.Dispose();
            _uploads.Dispose();
            _timeout.Dispose();
        }
        finally
        {
            Environment.SetEnvironmentVariable("JMAKA_STORAGE_ROOT", _previousRoot);
            _root.Delete(recursive: true);
        }
    }

    [MediaFact]
    public async Task NormalizeAndPreview_KeepLeadingSilenceAndStopAllTracksAtTheLastPicture()
    {
        await CreateLegacyAsync();
        var legacy = FilePath("legacy.mp4");
        var metadata = await MediaTools.GetVideoMetadataAsync(legacy, _timeout.Token);
        Assert.Equal((5d, 2), metadata);
        var normalized = await NormalizeAsync(legacy, 5);
        foreach (var path in new[] { legacy, normalized })
        {
            var preview = FilePath($"preview-{Path.GetFileName(path)}");
            await using (var output = File.Create(preview))
                await MediaTools.CopyAudioTrackAsync(path, 1, output, _timeout.Token);
            await AssertSignalAsync(preview, 5, 1.5, 4.5);
        }
        await AssertSignalAsync(normalized, 5, 1.5, 4.5, track: 1);
        await AssertSignalAsync(normalized, 5, 0, 5);
        Assert.Empty(_root.GetFiles("*.part"));
    }

    [MediaFact]
    public async Task SingleDelayedTrack_NormalizesWithoutStallingTheVideoEncoder()
    {
        var raw = FilePath("late-audio.mp4");
        await RunAsync("-f", "lavfi", "-i", "color=size=96x54:rate=24:d=5",
            "-itsoffset", "1.5", "-f", "lavfi", "-i", "sine=frequency=800:sample_rate=48000:duration=3",
            "-c:v", "libx264", "-threads", "1", "-c:a", "aac", raw);
        var normalized = await NormalizeAsync(raw, 5);
        await AssertSignalAsync(normalized, 5, 1.5, 4.5);
        Assert.Empty(_root.GetFiles("*.part"));
    }

    [MediaFact]
    public async Task LegacyExport_PreservesAudioOffsetAcrossTrimsSpeedAndSilentSegments()
    {
        await CreateLegacyAsync();
        await RunAsync("-f", "lavfi", "-i", "color=c=red:size=96x54:rate=24:d=1",
            "-c:v", "libx264", "-threads", "1", FilePath("silent.mp4"));
        var delayed = new VideoProcessClip("legacy.mp4", null, null, null, AudioTrack: 1);
        var cut = await ExportAsync(2.2, false, delayed with { TrimEndSec = 2.2 });
        await AssertSignalAsync(cut, 53d / 24, 1.5, 53d / 24);
        var fast = await ExportAsync(2, false, delayed with { TrimStartSec = 1, Speed = 2 });
        await AssertSignalAsync(fast, 2, 0.25, 1.75);

        // The middle segment contains audio only between source times 1.5 and 2.0.
        var mixed = await ExportAsync(2.25, false, new("silent.mp4", null, null, null),
            delayed with { Segments = [new(1, 2), new(4.75, 5)] });
        await AssertSignalAsync(mixed, 2.25, 1.5, 2);
        await ExportAsync(5, true, delayed);
        var full = await ExportAsync(5, false, delayed with { AudioTrack = 0 });
        await AssertSignalAsync(full, 5, 0, 5);
    }

    [MediaFact]
    public async Task CutInsideFinalSlowFrame_KeepsTheVisiblePictureAndAudioTime()
    {
        await RunAsync("-f", "lavfi", "-i", @"color=c=red:size=96x54:rate=2:d=4,drawbox=color=blue:t=fill:enable=gte(t\,3.5)",
            "-f", "lavfi", "-i", @"sine=frequency=600:sample_rate=48000:duration=4,volume=enable=lt(t\,3.75):volume=0",
            "-c:v", "libx264", "-threads", "1", "-c:a", "aac", FilePath("slow.mp4"));
        var clip = new VideoProcessClip("slow.mp4", 3.25, 3.75, null);
        var boundary = await ExportAsync(0.5, false, clip);
        var pixels = FilePath("frames.rgb");
        await RunAsync("-i", boundary, "-vf", "scale=1:1", "-pix_fmt", "rgb24", "-f", "rawvideo", pixels);
        var rgb = await File.ReadAllBytesAsync(pixels, _timeout.Token);
        Assert.Equal(12 * 3, rgb.Length);
        for (var i = 0; i < 12; i++)
            Assert.True(rgb[i * 3 + (i < 6 ? 0 : 2)] > 180, $"Wrong picture at frame {i}");

        var last = await ExportAsync(4 - 3.6, false, clip with { TrimStartSec = 3.6, TrimEndSec = 4 });
        await AssertSignalAsync(last, 10d / 24, 0.15, 0.4);
    }

    [MediaFact]
    public async Task RawMatroskaWithoutStreamDuration_PadsOnlyToDecodedPictureBoundary()
    {
        var raw = FilePath("no-duration.mkv");
        await RunAsync("-f", "lavfi", "-i", "color=size=96x54:rate=24:d=3",
            "-f", "lavfi", "-i", "sine=frequency=600:sample_rate=48000:duration=1",
            "-c:v", "libx264", "-threads", "1", "-c:a", "pcm_s16le", raw);
        var normalized = await NormalizeAsync(raw, 3);
        await AssertSignalAsync(normalized, 3, 0, 1);
        Assert.Empty(_root.GetFiles("*.part"));
    }

    [MediaFact]
    public async Task VideoStartingAfterAudio_UsesPictureOriginAndPadsMissingTail()
    {
        var raw = FilePath("late-video.mp4");
        await RunAsync("-itsoffset", "1", "-f", "lavfi", "-i", "color=size=96x54:rate=24:d=3",
            "-f", "lavfi", "-i", "sine=frequency=600:sample_rate=48000:duration=3",
            "-fps_mode", "passthrough", "-c:v", "libx264", "-threads", "1", "-c:a", "aac", raw);
        Assert.Equal(1, (await MediaTools.ReadVideoTimingAsync(raw, _timeout.Token)).Start);
        var normalized = await NormalizeAsync(raw, 3);
        await AssertSignalAsync(normalized, 3, 0, 2);
        var output = await ExportAsync(3, false, new VideoProcessClip("late-video.mp4", null, null, null));
        await AssertSignalAsync(output, 3, 0, 2);
    }

    private Task CreateLegacyAsync() => RunAsync(
        "-f", "lavfi", "-i", "color=c=green:size=96x54:rate=24:d=5",
        "-f", "lavfi", "-i", "sine=frequency=400:sample_rate=48000:duration=7",
        "-itsoffset", "1.5", "-f", "lavfi", "-i", "sine=frequency=800:sample_rate=48000:duration=3",
        "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-threads", "1",
        "-c:a", "aac", FilePath("legacy.mp4"));

    private async Task<string> NormalizeAsync(string source, double expected)
    {
        var temporary = FilePath("upload.mp4");
        File.Copy(source, temporary);
        var job = _uploads.Enqueue("input.mp4", temporary, "normalized.mp4", FilePath("normalized.mp4"), 7)!;
        while (job.Status is UploadNormalizeJobStatus.QUEUED or UploadNormalizeJobStatus.RUNNING)
            await Task.Delay(20, _timeout.Token);
        Assert.True(job.Status == UploadNormalizeJobStatus.SUCCEEDED, job.Error);
        Assert.Equal(expected, job.DurationSeconds);
        var timing = await MediaTools.ReadVideoTimingAsync(job.OutputPath, _timeout.Token);
        Assert.Equal((long)Math.Round(expected * 24), timing.Frames);
        Assert.All(timing.AudioTracks, audio => Assert.InRange(Math.Abs(audio.Duration - expected), 0, 1d / 24));
        return job.OutputPath;
    }

    private async Task<string> ExportAsync(double duration, bool muted, params VideoProcessClip[] clips)
    {
        var request = JsonSerializer.Deserialize<VideoProcessRequest>("""{"OutputWidth":96,"TargetSizeMb":10}""")! with
        {
            StoredName = clips[0].StoredName,
            OutputAspectRatio = 16d / 9,
            SourceClips = clips,
            MuteAudio = muted
        };
        var paths = clips.Select(clip => FilePath(clip.StoredName)).ToList();
        var job = _processing.Enqueue(request, paths, FilePath($"{Guid.NewGuid():N}.mp4"), "timing").Job!;
        while (job.Status is FfmpegJobStatus.QUEUED or FfmpegJobStatus.RUNNING)
            await Task.Delay(20, _timeout.Token);
        Assert.True(job.Status == FfmpegJobStatus.SUCCEEDED, job.Error);
        Assert.Equal(duration, job.DurationSeconds);
        var timing = await MediaTools.ReadVideoTimingAsync(job.OutputPath, _timeout.Token);
        Assert.Equal((long)Math.Round(duration * 24), timing.Frames);
        Assert.Equal(muted ? 0 : 1, timing.AudioTracks.Count);
        return job.OutputPath;
    }

    private async Task AssertSignalAsync(string path, double duration, double start, double end, int track = 0)
    {
        // Decode the actual samples. Container durations alone cannot tell whether an empty edit was lost.
        var pcm = FilePath("signal.pcm");
        await RunAsync("-i", path, "-map", $"0:a:{track}", "-ac", "1", "-ar", "8000", "-f", "s16le", pcm);
        var samples = await File.ReadAllBytesAsync(pcm, _timeout.Token);
        var active = Enumerable.Range(0, samples.Length / 2)
            .Where(i => Math.Abs((int)BitConverter.ToInt16(samples, i * 2)) > 500).ToArray();
        Assert.NotEmpty(active);
        Assert.InRange(Math.Abs(samples.Length / 16000d - duration), 0, 1d / 24);
        Assert.InRange(Math.Abs(active[0] / 8000d - start), 0, 1d / 24);
        Assert.InRange(Math.Abs(active[^1] / 8000d - end), 0, 1d / 24);
    }

    private async Task RunAsync(params string[] args)
    {
        var start = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            ArgumentList = { "-nostdin", "-v", "error", "-y" }
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(_timeout.Token); }
        finally { if (!process.HasExited) process.Kill(true); }
        Assert.True(process.ExitCode == 0, await error);
    }

    private sealed class MediaFactAttribute : FactAttribute
    {
        public MediaFactAttribute()
        {
            if (!MediaTools.HasCommand("ffmpeg") || !MediaTools.HasCommand("ffprobe")) Skip = "Requires ffmpeg and ffprobe";
        }
    }
}
