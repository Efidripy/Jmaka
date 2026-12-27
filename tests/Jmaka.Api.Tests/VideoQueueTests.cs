using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Jmaka.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Jmaka.Api.Tests;

[CollectionDefinition("Video storage", DisableParallelization = true)]
public sealed class VideoStorageCollection;

[Collection("Video storage")]
public sealed class VideoQueueTests : IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("jmaka-video-");
    private readonly string? _previousRoot = Environment.GetEnvironmentVariable("JMAKA_STORAGE_ROOT");
    private FfmpegJobQueueService _processing = null!;
    private UploadNormalizeQueueService _uploads = null!;

    private string FilePath(string name) => Path.Combine(_root.FullName, name);
    private static VideoProcessRequest Request => JsonSerializer.Deserialize<VideoProcessRequest>("""{"StoredName":"source.mp4","TargetSizeMb":10}""")!;

    public Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable("JMAKA_STORAGE_ROOT", _root.FullName);
        var options = Options.Create(new FfmpegQueueOptions { EnableRamBasedFallback = false });
        _processing = new(NullLogger<FfmpegJobQueueService>.Instance, options, null!, NullLoggerFactory.Instance);
        _uploads = new(NullLogger<UploadNormalizeQueueService>.Instance, NullLoggerFactory.Instance, null!);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _processing.StopAsync(CancellationToken.None);
            await _uploads.StopAsync(CancellationToken.None);
            _processing.Dispose();
            _uploads.Dispose();
        }
        finally
        {
            Environment.SetEnvironmentVariable("JMAKA_STORAGE_ROOT", _previousRoot);
            _root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Restart_ExpiresWaitingJobsAndRemovesInterruptedFiles()
    {
        var expired = new FfmpegJob { JobId = Guid.NewGuid(), Status = FfmpegJobStatus.QUEUED };
        var running = new FfmpegJob { JobId = Guid.NewGuid(), Status = FfmpegJobStatus.RUNNING, OutputPath = FilePath("incomplete.mp4") };
        await File.WriteAllTextAsync(running.OutputPath + ".part", "");
        await File.WriteAllTextAsync(FilePath("data/ffmpeg-jobs.json"), JsonSerializer.Serialize(new[] { running, expired }));
        var uploads = Enumerable.Range(0, 8).Select(i => new UploadNormalizeJobState
        {
            JobId = Guid.NewGuid(),
            Status = UploadNormalizeJobStatus.QUEUED,
            UploadTempPath = FilePath($"stale-{i}.upload.mp4"),
            OutputPath = FilePath($"stale-{i}.mp4")
        }).ToArray();
        foreach (var upload in uploads) await File.WriteAllTextAsync(upload.UploadTempPath, "");
        await File.WriteAllTextAsync(FilePath("data/upload-normalize-jobs.json"), JsonSerializer.Serialize(uploads));

        await _processing.StartAsync(CancellationToken.None);
        await _uploads.StartAsync(CancellationToken.None);

        Assert.Equal(FfmpegJobStatus.EXPIRED, _processing.Get(expired.JobId)?.Status);
        Assert.Equal("service_restarted", _processing.Get(running.JobId)?.Error);
        Assert.False(File.Exists(running.OutputPath + ".part"));
        foreach (var upload in uploads)
        {
            Assert.Null(_uploads.Get(upload.JobId));
            Assert.False(File.Exists(upload.UploadTempPath));
        }
    }

    [Fact]
    public async Task UploadQueue_NeverAcknowledgesADroppedItem()
    {
        // Keep the worker stopped to fill the channel deterministically.
        await File.WriteAllTextAsync(FilePath("data/upload-normalize-jobs.json"), "[]");
        UploadNormalizeJobState? Add(int index) => _uploads.Enqueue("test", FilePath($"{index}.upload"), $"{index}.mp4", FilePath($"{index}.mp4"), 1);
        var first = Add(0)!;
        for (var i = 1; i < 8; i++) Assert.NotNull(Add(i));
        Assert.True(_uploads.IsPathInUse(first.UploadTempPath));
        Assert.True(_uploads.IsPathInUse(first.OutputPath + ".timing.part"));
        await File.WriteAllTextAsync(first.UploadTempPath, "");
        Assert.True(_uploads.Cancel(first.JobId));
        Assert.False(File.Exists(first.UploadTempPath));
        Assert.False(_uploads.IsPathInUse(first.UploadTempPath));
        Assert.Null(Add(8));
    }

    [Fact]
    public void Viewport_FlipsBeforeCounterclockwiseRotationAndScalesOffset()
    {
        var request = Request with { RotateDeg = -90, FlipH = true, VerticalOffsetPx = 90, OutputWidth = 854 };
        var plan = _processing.Plan(request, [(5, 0)]);
        var filter = FfmpegJobQueueService.BuildViewportFilter(request, null, plan);
        Assert.StartsWith("hflip,transpose=cclock,scale=854:480:", filter);
        Assert.Contains("(ih-oh)/2+60", filter);
    }

    [MediaFact]
    public async Task TwoPass_UsesRotatedViewportCropAndSlowsBothStreams()
    {
        var input = await CreateSourceAsync();
        await _processing.StartAsync(CancellationToken.None);
        var request = Request with
        {
            EncodingMode = "MAX_QUALITY",
            RotateDeg = 90,
            FlipV = true,
            Speed = 0.25,
            CropX = 0.5,
            CropY = 0,
            CropW = 0.5,
            CropH = 0.5,
            Segments = [new(1.0, 1.5)]
        };
        var job = _processing.Enqueue(request, [input], FilePath("render.mp4"), "two-pass").Job!;
        await WaitAsync(() => job.Status == FfmpegJobStatus.RUNNING);
        var canceled = _processing.Enqueue(request, [input], FilePath("canceled.mp4"), "cancel").Job!;
        Assert.True(_processing.IsPathInUse(input));
        Assert.True(_processing.Cancel(canceled.JobId));
        await AssertRenderedAsync(job, 2);
        Assert.Equal(FfmpegJobStatus.CANCELED, canceled.Status);
        Assert.False(File.Exists(canceled.OutputPath));

        var pixels = FilePath("sample.rgb");
        await RunAsync("ffmpeg", "-v", "error", "-i", job.OutputPath, "-vf", "crop=2:2:iw*0.15:ih*0.15",
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", pixels);
        var rgb = await File.ReadAllBytesAsync(pixels);
        Assert.True(rgb[0] > 190 && rgb[1] > 190 && rgb[2] < 60, $"Expected yellow, got {rgb[0]},{rgb[1]},{rgb[2]}");
        Assert.Empty(_root.GetFiles("pass-*"));
    }

    [MediaFact]
    public async Task CancelRunning_NeverPublishesAnIncompleteFile()
    {
        var input = await CreateSourceAsync();
        await _processing.StartAsync(CancellationToken.None);
        var job = _processing.Enqueue(Request with { Speed = 0.25 }, [input], FilePath("stopped.mp4"), "stop").Job!;
        await WaitAsync(() => job.Status != FfmpegJobStatus.QUEUED);
        Assert.True(_processing.Cancel(job.JobId));
        await _processing.StopAsync(CancellationToken.None);
        Assert.Equal(FfmpegJobStatus.CANCELED, job.Status);
        Assert.False(File.Exists(job.OutputPath));
        Assert.False(File.Exists(job.OutputPath + ".part"));
        Assert.True(File.Exists(input));
    }

    [MediaFact]
    public async Task StagedExport_StitchesExactNonKeyframeSegmentsAndPadsSilentClip()
    {
        var input = await CreateSourceAsync();
        var portrait = FilePath("portrait.mp4");
        await RunAsync("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=c=cyan:size=240x320:rate=25:d=4",
            "-c:v", "libx264", "-threads", "1", "-g", "100", portrait);
        await _processing.StartAsync(CancellationToken.None);
        var request = Request with
        {
            Speed = 2,
            SourceClips =
            [
                new("source.mp4", null, null, [new(1.1, 1.6), new(2, 2.5)]),
                new("portrait.mp4", 2, 3, null)
            ]
        };
        var job = _processing.Enqueue(request, [input, portrait], FilePath("joined.mp4"), "segments").Job!;
        await AssertRenderedAsync(job, 1);
        Assert.Empty(_root.GetDirectories("tmp-*"));
    }

    [MediaFact]
    public async Task PerClipFramingSpeedAndAudioMatchOnDirectAndStagedExports()
    {
        var a = await CreatePortraitAsync();
        var b = FilePath("b.mp4");
        File.Copy(a, b);
        await _processing.StartAsync(CancellationToken.None);
        foreach (var staged in new[] { false, true })
        {
            VideoProcessSegment[] cuts = staged ? [new(0, 0.25), new(1.25, 1.5)] : [new(0, 0.5)];
            var request = Request with
            {
                OutputAspectRatio = 16d / 9,
                SourceClips =
                [
                    new("portrait.mp4", null, null, cuts, OffsetY: 0, Speed: 0.5, AudioTrack: 1),
                    new("b.mp4", 0, 2, null, OffsetY: 1, Speed: 2, AudioTrack: -1)
                ]
            };
            var job = _processing.Enqueue(request, [a, b], FilePath($"clips-{staged}.mp4"), "clips").Job!;
            await AssertRenderedAsync(job, 2);
            Assert.Equal("1280,720,24/1", await VideoProfileAsync(job.OutputPath));
            Assert.True(new FileInfo(job.OutputPath).Length <= job.Plan!.LimitBytes);
            var first = await PixelsAsync(job.OutputPath, "0.35");
            var last = await PixelsAsync(job.OutputPath, "1.5");
            Assert.True(first[30] > 190 && first[32] < 60);
            Assert.True(last[30] < 60 && last[32] > 190);

            var pcm = FilePath($"audio-{staged}.pcm");
            await RunAsync("ffmpeg", "-v", "error", "-i", job.OutputPath, "-map", "0:a:0", "-ac", "1", "-ar", "8000", "-f", "s16le", pcm);
            var audio = await File.ReadAllBytesAsync(pcm);
            Assert.Contains(audio[3200..10000], x => x != 0);
            Assert.DoesNotContain(audio[20000..28000], x => x != 0);
        }
    }

    [MediaFact]
    public async Task PortraitOverlay_IsContainedInFinalFrameAndVidcovOmitsAudio()
    {
        var input = await CreatePortraitAsync();
        const string overlay = "video-overlays/banner.png";
        await RunAsync("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=c=white:size=64x36", "-frames:v", "1", FilePath(overlay));
        await _processing.StartAsync(CancellationToken.None);
        var request = Request with { EncodingMode = "VIDCOV", OutputAspectRatio = 9d / 16, OverlayTemplateRelativePath = overlay };
        var job = _processing.Enqueue(request, [input], FilePath("vidcov.mp4"), "vidcov").Job!;
        await WaitAsync(() => job.Status is not (FfmpegJobStatus.QUEUED or FfmpegJobStatus.RUNNING));
        Assert.True(job.Status == FfmpegJobStatus.SUCCEEDED, job.Error);
        Assert.Equal("404,720,24/1", await VideoProfileAsync(job.OutputPath));
        Assert.False(await MediaTools.HasAudioStreamAsync(job.OutputPath, CancellationToken.None));
        var pixels = await PixelsAsync(job.OutputPath, "0.5");
        Assert.True(pixels[0] > 190 && pixels[2] < 60);
        Assert.True(pixels[30] > 220 && pixels[31] > 220 && pixels[32] > 220);
        Assert.True(pixels[54] < 60 && pixels[56] > 190);
    }

    [MediaFact]
    public async Task QuarterTurnAndZoom_AreAppliedBeforeFramingTheSource()
    {
        var source = await CreateSourceAsync();
        await _processing.StartAsync(CancellationToken.None);
        var request = Request with
        {
            OutputAspectRatio = 1,
            SourceClips = [new("source.mp4", 0, 0.5, null, OffsetX: 1, OffsetY: 1, Zoom: 1.5, RotateDeg: 90, FlipH: true)]
        };
        var job = _processing.Enqueue(request, [source], FilePath("square.mp4"), "zoom").Job!;
        await AssertRenderedAsync(job, 0.5);
        Assert.Equal("1280,1280,24/1", await VideoProfileAsync(job.OutputPath));
        var pixels = await PixelsAsync(job.OutputPath, "0.2");
        Assert.True(pixels[33] > 190 && pixels[34] < 60 && pixels[35] < 60);
    }

    [MediaFact]
    public async Task EncoderOvershootCannotPublishAnOversizedFile()
    {
        var input = FilePath("source.mp4");
        await RunAsync("ffmpeg", "-v", "error", "-f", "lavfi", "-i",
            "testsrc2=size=640x360:rate=24:duration=0.5,noise=alls=90:allf=t+u:all_seed=123",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "15", "-threads", "1", input);
        await _processing.StartAsync(CancellationToken.None);
        var request = Request with { OutputAspectRatio = 16d / 9, TargetSizeMb = 0.1 };
        var job = _processing.Enqueue(request, [input], FilePath("limited.mp4"), "size").Job!;
        await WaitAsync(() => job.Status is not (FfmpegJobStatus.QUEUED or FfmpegJobStatus.RUNNING));
        Assert.True(job.Plan!.CanExport);
        Assert.False(File.Exists(job.OutputPath + ".part"));
        // Different x264 builds can fit this short noise burst without overshooting.
        if (job.Status == FfmpegJobStatus.SUCCEEDED)
        {
            Assert.True(new FileInfo(job.OutputPath).Length <= job.Plan.LimitBytes);
        }
        else
        {
            Assert.Equal("video_size_limit_exceeded", job.Error);
            Assert.False(File.Exists(job.OutputPath));
        }
    }

    [MediaFact]
    public async Task ImpossibleBudgetAndInvalidTrackFailBeforePublication()
    {
        var input = await CreateSourceAsync();
        await _processing.StartAsync(CancellationToken.None);
        foreach (var (request, code) in new[]
        {
            (Request with { TargetSizeMb = 0.1 }, "video_size_limit_too_small"),
            (Request with { SourceClips = [new("source.mp4", null, null, null, AudioTrack: 1)] }, "video_audio_track_unavailable")
        })
        {
            var job = _processing.Enqueue(request, [input], FilePath("unpublishable.mp4"), "reject").Job!;
            await WaitAsync(() => job.Status is not (FfmpegJobStatus.QUEUED or FfmpegJobStatus.RUNNING));
            Assert.Equal(FfmpegJobStatus.FAILED, job.Status);
            Assert.Equal(code, job.Error);
            Assert.False(File.Exists(job.OutputPath));
            Assert.False(File.Exists(job.OutputPath + ".part"));
        }
    }

    [MediaFact]
    public async Task Upload_PublishesCanonicalVideoAndHistory()
    {
        var input = await CreateSourceAsync();
        await _uploads.StartAsync(CancellationToken.None);
        var job = _uploads.Enqueue("input.mp4", input, "normalized.mp4", FilePath("normalized.mp4"), 4)!;
        await WaitAsync(() => job.Status is not (UploadNormalizeJobStatus.QUEUED or UploadNormalizeJobStatus.RUNNING));
        Assert.True(job.Status == UploadNormalizeJobStatus.SUCCEEDED, job.Error);
        Assert.Equal(new FileInfo(job.OutputPath).Length, job.Size);
        Assert.False(File.Exists(job.OutputPath + ".part"));
        Assert.False(File.Exists(input));
        Assert.Contains("video/normalized.mp4", await File.ReadAllTextAsync(FilePath("data/video-history.json")));
    }

    private static Task<string> VideoProfileAsync(string path) => RunAsync("ffprobe", "-v", "error", "-select_streams", "v:0",
        "-show_entries", "stream=width,height,r_frame_rate", "-of", "csv=p=0", path);

    private async Task<byte[]> PixelsAsync(string path, string seconds)
    {
        var rgb = FilePath("pixels.rgb");
        await RunAsync("ffmpeg", "-y", "-v", "error", "-ss", seconds, "-i", path, "-vf", "scale=2:10:flags=neighbor",
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", rgb);
        return await File.ReadAllBytesAsync(rgb);
    }

    private async Task<string> CreatePortraitAsync()
    {
        var path = FilePath("portrait.mp4");
        await RunAsync("ffmpeg", "-v", "error", "-f", "lavfi", "-i",
            "color=c=lime:size=180x320:rate=24:d=2,drawbox=x=0:y=0:w=180:h=96:c=red:t=fill,drawbox=x=0:y=224:w=180:h=96:c=blue:t=fill",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=2", "-f", "lavfi", "-i", "sine=frequency=997:sample_rate=48000:duration=2",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-threads", "1", "-c:a", "aac", path);
        return path;
    }

    private async Task<string> CreateSourceAsync()
    {
        var path = FilePath("source.mp4");
        await RunAsync("ffmpeg", "-v", "error", "-f", "lavfi", "-i",
            "color=c=red:size=320x180:rate=25:d=4,drawbox=x=160:y=0:w=160:h=90:c=blue:t=fill," +
            "drawbox=x=0:y=90:w=160:h=90:c=yellow:t=fill,drawbox=x=160:y=90:w=160:h=90:c=lime:t=fill",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=4", "-c:v", "libx264", "-g", "100",
            "-threads", "1", "-c:a", "aac", path);
        return path;
    }

    private static async Task AssertRenderedAsync(FfmpegJob job, double expectedSeconds)
    {
        await WaitAsync(() => job.Status is not (FfmpegJobStatus.QUEUED or FfmpegJobStatus.RUNNING));
        Assert.True(job.Status == FfmpegJobStatus.SUCCEEDED, job.Error);
        Assert.Equal(expectedSeconds, job.DurationSeconds);
        Assert.False(File.Exists(job.OutputPath + ".part"));
        foreach (var stream in new[] { "v:0", "a:0" })
        {
            var seconds = await RunAsync("ffprobe", "-v", "error", "-select_streams", stream,
                "-show_entries", "stream=duration", "-of", "csv=p=0", job.OutputPath);
            Assert.InRange(double.Parse(seconds, CultureInfo.InvariantCulture), expectedSeconds - 0.15, expectedSeconds + 0.15);
        }
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!done()) await Task.Delay(10, timeout.Token);
    }

    private static async Task<string> RunAsync(string command, params string[] args)
    {
        var start = new ProcessStartInfo(command) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { if (!process.HasExited) process.Kill(true); }
        Assert.True(process.ExitCode == 0, await error);
        return (await output).Trim();
    }

    private sealed class MediaFactAttribute : FactAttribute
    {
        public MediaFactAttribute()
        {
            if (!MediaTools.HasCommand("ffmpeg") || !MediaTools.HasCommand("ffprobe")) Skip = "Requires ffmpeg and ffprobe";
        }
    }
}
