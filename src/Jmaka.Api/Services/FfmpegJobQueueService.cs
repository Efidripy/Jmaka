using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using Jmaka.Api.Storage;
using Microsoft.Extensions.Options;

namespace Jmaka.Api.Services;

public enum EncodingMode
{
    MAX_QUALITY,
    BALANCED,
    ULTRA_SAFE,
    VIDCOV
}

public sealed class FfmpegQueueOptions
{
    public EncodingMode DefaultEncodingMode { get; set; } = EncodingMode.BALANCED;
    public int BalancedDurationLimitSeconds { get; set; } = 120;
    public bool EnableRamBasedFallback { get; set; } = true;
    public int MinAvailableRamMbFor720p2Pass { get; set; } = 1200;
    public int MinAvailableRamMbFor720pAny { get; set; } = 800;
    public int RamSafetyMarginMb { get; set; } = 200;
    public int MaxConcurrentFfmpegJobs { get; set; } = 1;
    public int FfmpegQueueMaxLength { get; set; } = 200;
    public int FfmpegQueueJobTtlMinutes { get; set; } = 180;
    public int FfmpegQueuePollIntervalMs { get; set; } = 200;
    public string FfmpegQueueOnOverflow { get; set; } = "REJECT_429";
    public int JobHistoryCap { get; set; } = 1000;
}

public enum FfmpegJobStatus { QUEUED, RUNNING, SUCCEEDED, FAILED, CANCELED, EXPIRED }

internal sealed class FfmpegJob
{
    public Guid JobId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset TtlAtUtc { get; set; }
    public EncodingMode RequestedMode { get; set; }
    public EncodingMode ResolvedMode { get; set; }
    public string? RamDecision { get; set; }
    public double? DurationSeconds { get; set; }
    public VideoExportPlan? Plan { get; set; }
    public string InputPath { get; set; } = string.Empty;
    public List<string> InputPaths { get; set; } = new();
    public string OutputPath { get; set; } = string.Empty;
    public string? RelativeOutputPath { get; set; }
    public FfmpegJobStatus Status { get; set; }
    public string? Progress { get; set; }
    public string? Error { get; set; }
    public string? CorrelationId { get; set; }
    public VideoProcessRequest Request { get; set; } = default!;
}

internal record EnqueueResult(bool Accepted, bool QueueFull, FfmpegJob? Job);

internal interface IFfmpegJobQueue
{
    VideoExportPlan Plan(VideoProcessRequest request, IReadOnlyList<(double DurationSeconds, int AudioTrackCount)> sources);
    EnqueueResult Enqueue(VideoProcessRequest request, IReadOnlyList<string> inputPaths, string outputPath, string correlationId);
    FfmpegJob? Get(Guid jobId);
    bool Cancel(Guid jobId);
    bool IsPathInUse(string path);
}

internal sealed class FfmpegJobQueueService : BackgroundService, IFfmpegJobQueue
{
    private static readonly Regex FfmpegTimeRegex = new(@"time=(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FfmpegOutTimeMsRegex = new(@"out_time_ms=(\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly ILogger<FfmpegJobQueueService> _logger;
    private readonly FfmpegQueueOptions _opts;
    private readonly AtomicJsonFileStore<List<FfmpegJob>> _jobStore;
    private readonly ConcurrentDictionary<Guid, FfmpegJob> _jobs = new();
    private readonly ConcurrentQueue<Guid> _queue = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _running = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly SemaphoreSlim _concurrency;
    private readonly object _admissionLock = new();
    private readonly ConcurrentDictionary<Guid, Task> _workerTasks = new();
    private readonly string _videoOverlayDir;

    public FfmpegJobQueueService(ILogger<FfmpegJobQueueService> logger, IOptions<FfmpegQueueOptions> opts, IWebHostEnvironment env, ILoggerFactory loggerFactory)
    {
        _logger = logger;
        _opts = opts.Value;
        _concurrency = new SemaphoreSlim(Math.Max(1, _opts.MaxConcurrentFfmpegJobs));
        var storageRoot = Environment.GetEnvironmentVariable("JMAKA_STORAGE_ROOT");
        if (string.IsNullOrWhiteSpace(storageRoot)) storageRoot = env.ContentRootPath;
        var videoOut = Path.Combine(storageRoot, "video-out");
        var dataDir = Path.Combine(storageRoot, "data");
        _videoOverlayDir = Path.Combine(storageRoot, "video-overlays");
        Directory.CreateDirectory(videoOut);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(_videoOverlayDir);
        var jobsPath = Path.Combine(dataDir, "ffmpeg-jobs.json");
        var legacyJobsPath = Path.Combine(videoOut, "jobs.json");
        if (!File.Exists(jobsPath) && File.Exists(legacyJobsPath))
        {
            File.Move(legacyJobsPath, jobsPath);
        }
        _jobStore = new AtomicJsonFileStore<List<FfmpegJob>>(jobsPath, static () => [],
            loggerFactory.CreateLogger<AtomicJsonFileStore<List<FfmpegJob>>>(), new JsonSerializerOptions { WriteIndented = true });
    }

    public VideoExportPlan Plan(VideoProcessRequest request, IReadOnlyList<(double DurationSeconds, int AudioTrackCount)> sources) =>
        VideoExportPlan.Create(request, sources, ParseMode(request.EncodingMode) ?? _opts.DefaultEncodingMode, _opts, ReadAvailableRamMb());

    public EnqueueResult Enqueue(VideoProcessRequest request, IReadOnlyList<string> inputPaths, string outputPath, string correlationId)
    {
        lock (_admissionLock)
        {
            ExpireQueuedJobs();
            var queuedCount = _jobs.Values.Count(j => j.Status == FfmpegJobStatus.QUEUED);
            if (queuedCount >= _opts.FfmpegQueueMaxLength)
            {
                if (string.Equals(_opts.FfmpegQueueOnOverflow, "DROP_OLDEST", StringComparison.OrdinalIgnoreCase))
                {
                    DropOldestQueued();
                }
                else
                {
                    return new EnqueueResult(false, true, null);
                }
            }

            var normalizedInputPaths = (inputPaths ?? Array.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (normalizedInputPaths.Count == 0)
            {
                throw new InvalidOperationException("input paths are required");
            }

            var job = new FfmpegJob
            {
                JobId = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow,
                TtlAtUtc = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, _opts.FfmpegQueueJobTtlMinutes)),
                RequestedMode = ParseMode(request.EncodingMode) ?? _opts.DefaultEncodingMode,
                ResolvedMode = _opts.DefaultEncodingMode,
                InputPath = normalizedInputPaths[0],
                InputPaths = normalizedInputPaths,
                OutputPath = outputPath,
                Status = FfmpegJobStatus.QUEUED,
                CorrelationId = correlationId,
                Request = request
            };

            _jobs[job.JobId] = job;
            try { PersistJobs(); }
            catch
            {
                _jobs.TryRemove(job.JobId, out _);
                throw;
            }
            _queue.Enqueue(job.JobId);
            _signal.Release();
            _logger.LogInformation("Queue enqueue: jobId={id}, len={len}, mode={requestedMode}", job.JobId, _queue.Count, job.RequestedMode);
            return new EnqueueResult(true, false, job);
        }
    }

    public FfmpegJob? Get(Guid jobId) => _jobs.TryGetValue(jobId, out var job) ? job : null;

    public bool IsPathInUse(string path)
    {
        foreach (var job in _jobs.Values.Where(x => x.Status is FfmpegJobStatus.QUEUED or FfmpegJobStatus.RUNNING))
        {
            if (MediaTools.SamePath(job.InputPath, path) || job.InputPaths.Any(input => MediaTools.SamePath(input, path)) ||
                MediaTools.SamePath(job.OutputPath, path) || MediaTools.SamePath(job.OutputPath + ".part", path)) return true;
            if (job.Request?.OverlayTemplateRelativePath is { Length: > 0 } overlay &&
                MediaTools.SamePath(Path.Combine(_videoOverlayDir, Path.GetFileName(overlay)), path)) return true;
            var directory = Path.GetDirectoryName(job.OutputPath);
            if (!MediaTools.SamePath(directory, Path.GetDirectoryName(path) ?? ".")) continue;
            var name = Path.GetFileName(path);
            if (name == $"tmp-{job.JobId:N}" || name.StartsWith($"pass-{job.JobId:N}-", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public bool Cancel(Guid jobId)
    {
        lock (_admissionLock)
        {
            if (!_jobs.TryGetValue(jobId, out var job) || job.Status is not (FfmpegJobStatus.QUEUED or FfmpegJobStatus.RUNNING)) return false;
            job.Status = FfmpegJobStatus.CANCELED;
            job.Error = "canceled_by_user";
            if (_running.TryGetValue(jobId, out var cts)) cts.Cancel();
            PersistJobs();
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await _signal.WaitAsync(stoppingToken);
            if (!_queue.TryDequeue(out var jobId)) continue;
            if (!_jobs.TryGetValue(jobId, out var job) || job.Status != FfmpegJobStatus.QUEUED) continue;
            await _concurrency.WaitAsync(stoppingToken);
            CancellationTokenSource linked;
            lock (_admissionLock)
            {
                if (job.Status != FfmpegJobStatus.QUEUED || job.TtlAtUtc <= DateTimeOffset.UtcNow)
                {
                    _concurrency.Release();
                    ExpireQueuedJobs();
                    continue;
                }
                linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                _running[jobId] = linked;
                job.Status = FfmpegJobStatus.RUNNING;
                job.Progress = "0%";
            }
            _logger.LogInformation("Semaphore: acquired, running={runningCount}, max={max}", _opts.MaxConcurrentFfmpegJobs - _concurrency.CurrentCount, _opts.MaxConcurrentFfmpegJobs);
            var worker = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    PersistJobs();
                    _logger.LogInformation("Queue start: jobId={id}", job.JobId);
                    await ExecuteJobAsync(job, linked.Token);
                }
                catch (Exception ex)
                {
                    lock (_admissionLock)
                    {
                        if (job.Status == FfmpegJobStatus.RUNNING)
                        {
                            _logger.LogError(ex, "Video processing failed for {JobId}", jobId);
                            job.Error = ex is VideoExportException ? ex.Message : "video_processing_failed";
                            job.Status = FfmpegJobStatus.FAILED;
                        }
                    }
                }
                finally
                {
                    lock (_admissionLock) _running.Remove(jobId);
                    linked.Dispose();
                    _concurrency.Release();
                    try { PersistJobs(); }
                    catch (IOException ex) { _logger.LogError(ex, "Failed to persist video job {JobId}", jobId); }
                    _logger.LogInformation("Semaphore: released, running={runningCount}, max={max}", _opts.MaxConcurrentFfmpegJobs - _concurrency.CurrentCount, _opts.MaxConcurrentFfmpegJobs);
                    _logger.LogInformation("Queue done: jobId={id}, status={status}, ms={elapsed}", job.JobId, job.Status, sw.ElapsedMilliseconds);
                }
            }, CancellationToken.None);
            _workerTasks[job.JobId] = worker;
            _ = worker.ContinueWith(
                completedTask => _workerTasks.TryRemove(job.JobId, out var _),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        var workers = _workerTasks.Values.ToArray();
        if (workers.Length > 0)
        {
            await Task.WhenAll(workers).WaitAsync(cancellationToken);
        }
    }

    private sealed class VideoExportException(string code) : Exception(code);

    private async Task ExecuteJobAsync(FfmpegJob job, CancellationToken ct)
    {
        var inputs = job.InputPaths is { Count: > 0 } ? job.InputPaths : [job.InputPath];
        var sources = new List<MediaTools.VideoTiming>(inputs.Count);
        foreach (var path in inputs)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("video not found");
            sources.Add(await MediaTools.ReadVideoTimingAsync(path, ct));
        }

        var request = job.Request;
        var plan = Plan(request, sources.Select(x => (x.Duration, x.AudioTracks.Count)).ToArray());
        job.Plan = plan;
        job.DurationSeconds = plan.DurationSeconds;
        job.ResolvedMode = plan.Mode;
        job.RamDecision = plan.LowMemory ? "low_ram_balanced_profile" :
            job.RequestedMode == EncodingMode.VIDCOV ? "vidcov_requested" :
            job.RequestedMode != plan.Mode ? "low_ram_for_2pass_720p" : "requested";
        if (!plan.CanExport) throw new VideoExportException(plan.Error!);

        string? overlay = null;
        if (!string.IsNullOrWhiteSpace(request.OverlayTemplateRelativePath))
        {
            overlay = Path.Combine(_videoOverlayDir, Path.GetFileName(request.OverlayTemplateRelativePath.Replace('\\', '/')));
            if (!File.Exists(overlay)) throw new FileNotFoundException("overlay not found");
        }

        var directory = Path.GetDirectoryName(job.OutputPath) ?? ".";
        var partPath = job.OutputPath + ".part";
        var passlog = Path.Combine(directory, $"pass-{job.JobId:N}");
        var twoPass = plan.Mode == EncodingMode.MAX_QUALITY;
        string? temporary = null;
        try
        {
            string? concatList = null;
            // Keep the number of simultaneous decoders bounded without reducing the requested resolution or fps.
            if (plan.Timeline.Count > (plan.LowMemory ? 1 : 2))
            {
                temporary = Path.Combine(directory, $"tmp-{job.JobId:N}");
                Directory.CreateDirectory(temporary);
                concatList = await RenderSegmentsAsync(job, plan, inputs, sources, temporary, ct);
            }

            var startPercent = concatList is null ? 0 : 50;
            var passes = twoPass ? 2 : 1;
            for (var pass = 1; pass <= passes; pass++)
            {
                var firstPass = twoPass && pass == 1;
                var audio = plan.HasAudio && !firstPass;
                var args = NewCommand();
                var filters = new List<string>();
                var videoLabel = "[v0]";
                var audioLabel = "[a0]";
                var overlayIndex = 1;
                if (concatList is not null)
                {
                    args.AddRange(["-threads", "1", "-f", "concat", "-i", concatList]);
                    filters.Add($"[0:v:0]settb=1/{plan.Fps},setpts=N[v0]");
                    if (audio) filters.Add("[0:a:0]asetpts=N/SR/TB[a0]");
                }
                else
                {
                    for (var i = 0; i < plan.Timeline.Count; i++)
                    {
                        var segment = plan.Timeline[i];
                        AddSegment(args, filters, inputs[segment.Input], sources[segment.Input], i, segment, request, plan, audio);
                    }
                    overlayIndex = plan.Timeline.Count;
                    if (plan.Timeline.Count > 1)
                    {
                        var labels = string.Concat(Enumerable.Range(0, plan.Timeline.Count).Select(i => audio ? $"[v{i}][a{i}]" : $"[v{i}]"));
                        videoLabel = "[joined]";
                        audioLabel = audio ? "[audio]" : "";
                        filters.Add($"{labels}concat=n={plan.Timeline.Count}:v=1:a={(audio ? 1 : 0)}{videoLabel}{audioLabel}");
                    }
                }

                if (overlay is not null)
                {
                    args.AddRange(["-i", overlay]);
                    filters.Add($"[{overlayIndex}:v:0]scale={plan.Width}:{plan.Height}:force_original_aspect_ratio=decrease,setsar=1[overlay]");
                    filters.Add($"{videoLabel}[overlay]overlay=(W-w)/2:(H-h)/2:format=auto,format=yuv420p[result]");
                    videoLabel = "[result]";
                }

                var rate = $"{plan.VideoKbps}k";
                args.AddRange(["-filter_complex", string.Join(';', filters), "-map", videoLabel,
                    "-c:v", "libx264", "-pix_fmt", "yuv420p", "-b:v", rate, "-threads", plan.LowMemory ? "1" : "2"]);
                if (twoPass)
                {
                    args.AddRange(["-pass", pass.ToString(CultureInfo.InvariantCulture), "-passlogfile", passlog]);
                }
                else
                {
                    args.AddRange(["-maxrate", rate, "-bufsize", $"{plan.VideoKbps * 2}k", "-preset", plan.LowMemory ? "superfast" : "veryfast"]);
                    if (plan.LowMemory) args.AddRange(["-tune", "zerolatency", "-x264-params", "ref=1:rc-lookahead=0:sync-lookahead=0"]);
                }
                if (audio) args.AddRange(["-map", audioLabel, "-c:a", "aac", "-b:a", $"{plan.AudioKbps}k"]);
                else args.Add("-an");
                if (firstPass) args.AddRange(["-f", "null", OperatingSystem.IsWindows() ? "NUL" : "/dev/null"]);
                else args.AddRange(["-movflags", "+faststart", "-f", "mp4", partPath]);

                var nextPercent = firstPass ? (startPercent + 100) / 2 : 100;
                await RunProcessAsync(job, args, startPercent, nextPercent, plan.DurationSeconds, ct);
                startPercent = nextPercent;
            }

            if (new FileInfo(partPath).Length > plan.LimitBytes) throw new VideoExportException("video_size_limit_exceeded");
            var media = await MediaTools.ReadVideoTimingAsync(partPath, ct);
            var frames = plan.Timeline.Sum(x => x.Frames);
            var expected = frames / (double)plan.Fps;
            var frameDuration = 1d / plan.Fps;
            if (media.Frames != frames || Math.Abs(media.Duration - expected) > frameDuration ||
                media.AudioTracks.Count != (plan.HasAudio ? 1 : 0) ||
                media.AudioTracks.Any(a => a.Duration <= 0 || Math.Abs(a.Start - media.Start) > frameDuration ||
                    Math.Abs(a.Start + a.Duration - media.Start - media.Duration) > frameDuration))
                throw new InvalidDataException("Rendered duration or audio streams differ from the export plan.");

            lock (_admissionLock)
            {
                ct.ThrowIfCancellationRequested();
                File.Move(partPath, job.OutputPath);
                job.RelativeOutputPath = $"video-out/{Path.GetFileName(job.OutputPath)}";
                job.Progress = "100%";
                job.Status = FfmpegJobStatus.SUCCEEDED;
            }
        }
        finally
        {
            TryDeleteFile(partPath);
            if (twoPass) CleanupPassLogs(passlog);
            if (temporary is not null) TryDeleteDirectory(temporary);
        }
    }

    private static List<string> NewCommand() =>
        ["-hide_banner", "-nostdin", "-y", "-progress", "pipe:2", "-nostats", "-filter_complex_threads", "1"];

    private static void AddSegment(List<string> args, List<string> filters, string path, MediaTools.VideoTiming timing, int input,
        VideoExportPlan.Segment segment, VideoProcessRequest request, VideoExportPlan plan, bool audio)
    {
        static string Number(double n) => n.ToString("0.#########", CultureInfo.InvariantCulture);
        // A cut can lie inside the very last frame. Keep the picture on screen at the cut, then
        // move both timelines together; seeking directly to the cut can discard that frame.
        var lead = timing.Frames is > 0 ? Math.Min(segment.Start, timing.Duration / timing.Frames.Value) : 0;
        var seek = timing.SeekOffset + (segment.Start - lead);
        args.AddRange(["-threads", "1", "-ss", Number(seek), "-t", Number(segment.Length + lead), "-i", path]);
        var viewport = BuildViewportFilter(request, segment.Clip, plan);
        // Cap both streams at the same frame boundary, including the last fractional atempo window.
        filters.Add($"[{input}:v:0]settb=AVTB,setpts=(PTS-{Number(lead)}/TB)/{Number(segment.Speed)},{viewport}," +
            $"tpad=stop_mode=clone:stop=-1,fps={plan.Fps}:start_time=0:round=up,trim=end_frame={segment.Frames},setpts=N/({plan.Fps}*TB),format=yuv420p[v{input}]");
        if (!audio) return;
        var samples = (long)segment.Frames * 48000 / plan.Fps;
        var sound = "anullsrc=r=48000:cl=stereo";
        if (segment.Track >= 0)
        {
            // Trim the lead or insert missing samples before changing tempo. Do not reset the track's own start.
            sound = $"[{input}:a:{segment.Track}]asetpts=PTS-{Number(lead)}/TB,aresample=48000:async=1:first_pts=0,aformat=channel_layouts=stereo";
            if (segment.Speed < 0.5) sound += $",atempo=0.5,atempo={Number(segment.Speed * 2)}";
            else if (segment.Speed != 1) sound += $",atempo={Number(segment.Speed)}";
            sound += ",apad";
        }
        filters.Add($"{sound},atrim=end_sample={samples},asetpts=N/SR/TB[a{input}]");
    }

    internal static string BuildViewportFilter(VideoProcessRequest request, VideoProcessClip? clip, VideoExportPlan plan)
    {
        var transform = ((clip?.FlipH ?? request.FlipH) == true ? "hflip," : "") +
                        ((clip?.FlipV ?? request.FlipV) == true ? "vflip," : "");
        transform += (((clip?.RotateDeg ?? request.RotateDeg ?? 0) % 360 + 360) % 360) switch
        {
            90 => "transpose=clock,",
            180 => "hflip,vflip,",
            270 => "transpose=cclock,",
            0 => "",
            _ => throw new ArgumentOutOfRangeException(nameof(request.RotateDeg))
        };
        var width = plan.ViewportWidth;
        var height = plan.ViewportHeight;
        if (request.OutputAspectRatio is null)
        {
            var offset = request.VerticalOffsetPx / (plan.Profile == "VIDCOV" ? 404 : 720) * height;
            var cropY = FormattableString.Invariant($"max(0\\,min(ih-oh\\,(ih-oh)/2+{offset}))");
            var crop = plan.LegacyCrop;
            var legacy = $"{transform}scale={width}:{height}:force_original_aspect_ratio=increase:force_divisible_by=2,crop={width}:{height}:(iw-ow)/2:{cropY},setsar=1";
            if (crop.Width != width || crop.Height != height)
                legacy += $",crop={crop.Width}:{crop.Height}:{crop.X}:{crop.Y},scale={plan.Width}:{plan.Height}:flags=lanczos";
            return legacy;
        }

        // Crop the rotated source first. A large zoom must not allocate an 8x intermediate image.
        var zoom = Math.Clamp(clip?.Zoom ?? 1, 1, 8);
        var x = Math.Clamp(clip?.OffsetX ?? 0.5, 0, 1);
        var y = Math.Clamp(clip?.OffsetY ?? 0.5, 0, 1);
        var aspect = request.OutputAspectRatio.Value;
        const string sar = "if(gt(sar,0),sar,1)";
        var cropW = FormattableString.Invariant($"max(2,min(iw,ih*{aspect}/{sar})/{zoom})");
        var cropH = FormattableString.Invariant($"max(2,min(ih,iw*{sar}/{aspect})/{zoom})");
        return FormattableString.Invariant($"{transform}crop='{cropW}':'{cropH}':(iw-ow)*{x}:(ih-oh)*{y}:exact=1,scale={width}:{height}:flags=lanczos,setsar=1");
    }

    private async Task<string> RenderSegmentsAsync(FfmpegJob job, VideoExportPlan plan, IReadOnlyList<string> inputs,
        IReadOnlyList<MediaTools.VideoTiming> sources, string directory, CancellationToken ct)
    {
        var files = new List<string>();
        double elapsed = 0;
        for (var i = 0; i < plan.Timeline.Count; i++)
        {
            var segment = plan.Timeline[i];
            var args = NewCommand();
            var filters = new List<string>();
            AddSegment(args, filters, inputs[segment.Input], sources[segment.Input], 0, segment, job.Request, plan, plan.HasAudio);
            args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "[v0]", "-c:v", "libx264",
                "-threads", "1", "-preset", "ultrafast", "-crf", "18"]);
            if (plan.HasAudio) args.AddRange(["-map", "[a0]", "-c:a", "pcm_s16le"]);
            var name = $"part-{i:000}.mkv";
            args.Add(Path.Combine(directory, name));
            var length = segment.Length / segment.Speed;
            await RunProcessAsync(job, args, elapsed * 50 / plan.DurationSeconds, (elapsed + length) * 50 / plan.DurationSeconds, length, ct);
            elapsed += length;
            files.Add($"file '{name}'");
        }

        var listPath = Path.Combine(directory, "concat-list.txt");
        await File.WriteAllLinesAsync(listPath, files, ct);
        return listPath;
    }

    private async Task RunProcessAsync(FfmpegJob job, List<string> args, double fromPercent, double untilPercent, double duration, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo { FileName = "ffmpeg", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = new Process { StartInfo = psi };
        if (!process.Start()) throw new InvalidOperationException("failed to start process");
        var outputTask = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        const int MaxDiagnosticChars = 32 * 1024;
        var stderrBuilder = new StringBuilder(MaxDiagnosticChars);
        var errorTask = Task.Run(async () =>
        {
            while (true)
            {
                var line = await process.StandardError.ReadLineAsync();
                if (line is null) break;
                if (stderrBuilder.Length < MaxDiagnosticChars)
                {
                    var remaining = MaxDiagnosticChars - stderrBuilder.Length;
                    stderrBuilder.AppendLine(line.Length <= remaining ? line : line[..remaining]);
                }
                var elapsed = ReadElapsedSeconds(line);
                if (elapsed is { } seconds)
                {
                    var fraction = Math.Clamp(seconds / duration, 0, 1);
                    var pct = Math.Round(fromPercent + (untilPercent - fromPercent) * fraction);
                    job.Progress = $"{Math.Min(99, pct)}%";
                }
            }
        });
        try
        {
            var waitExit = process.WaitForExitAsync(ct);
            while (!waitExit.IsCompleted)
            {
                await Task.WhenAny(waitExit, Task.Delay(1000, ct));
                if (waitExit.IsCompleted) break;

                // Emergency guard to avoid whole-host freeze on low-RAM VMs.
                var memMb = ReadAvailableRamMb();
                if (memMb > 0 && memMb < 520)
                {
                    _logger.LogWarning("Emergency stop: low available RAM during ffmpeg (jobId={jobId}, memAvailable={memMb}MB)", job.JobId, memMb);
                    try { process.Kill(entireProcessTree: true); } catch { }
                    throw new InvalidOperationException($"aborted_low_memory: available RAM dropped to {memMb}MB");
                }
            }
            await waitExit;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(errorTask, outputTask);
        }
        if (process.ExitCode != 0)
        {
            var err = stderrBuilder.ToString();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"process failed: {process.ExitCode}" : err);
        }
    }

    private static double? ReadElapsedSeconds(string line)
    {
        var outTimeMs = FfmpegOutTimeMsRegex.Match(line);
        if (outTimeMs.Success && long.TryParse(outTimeMs.Groups[1].Value, CultureInfo.InvariantCulture, out var elapsedUs))
            return elapsedUs / 1_000_000.0;
        var match = FfmpegTimeRegex.Match(line);
        if (!match.Success) return null;
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 3600 +
               double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * 60 +
               double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    internal static int ReadAvailableRamMb()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? (int)(status.AvailablePhysical / (1024 * 1024)) : 0;
        }

        try
        {
            if (OperatingSystem.IsLinux())
            {
                var line = File.ReadLines("/proc/meminfo").FirstOrDefault(x => x.StartsWith("MemAvailable:", StringComparison.Ordinal));
                var parts = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts is { Length: >= 2 } && long.TryParse(parts[1], out var kb)) return (int)(kb / 1024);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return 0;
    }

    private static EncodingMode? ParseMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (string.Equals(raw, "VIDCOV", StringComparison.OrdinalIgnoreCase)) return EncodingMode.VIDCOV;
        return Enum.TryParse<EncodingMode>(raw, true, out var mode) ? mode : null;
    }

    private static void CleanupPassLogs(string passLogBase)
    {
        TryDeleteFile($"{passLogBase}-0.log");
        TryDeleteFile($"{passLogBase}-0.log.mbtree");
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch { }
    }

    private void ExpireQueuedJobs()
    {
        var now = DateTimeOffset.UtcNow;
        var changed = false;
        foreach (var job in _jobs.Values.Where(j => j.Status == FfmpegJobStatus.QUEUED && j.TtlAtUtc <= now))
        {
            job.Status = FfmpegJobStatus.EXPIRED;
            job.Error = "ttl_expired";
            changed = true;
        }
        if (changed) PersistJobs();
    }

    private void DropOldestQueued()
    {
        var old = _jobs.Values.Where(j => j.Status == FfmpegJobStatus.QUEUED).OrderBy(j => j.CreatedAtUtc).FirstOrDefault();
        if (old is null) return;
        old.Status = FfmpegJobStatus.CANCELED;
        old.Error = "queue_overflow";
        PersistJobs();
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await _jobStore.InitializeAsync(cancellationToken);
        var jobs = await _jobStore.ReadAsync(cancellationToken);
        foreach (var job in jobs.OrderBy(x => x.CreatedAtUtc))
        {
            _jobs[job.JobId] = job;
            if (job.Status == FfmpegJobStatus.RUNNING)
            {
                job.Status = FfmpegJobStatus.FAILED;
                job.Error = "service_restarted";
                TryDeleteFile(job.OutputPath + ".part");
            }
            else if (job.Status == FfmpegJobStatus.QUEUED)
            {
                if (job.TtlAtUtc <= DateTimeOffset.UtcNow)
                {
                    job.Status = FfmpegJobStatus.EXPIRED;
                    job.Error = "ttl_expired";
                    continue;
                }
                _queue.Enqueue(job.JobId);
                _signal.Release();
            }
        }
        PersistJobs();
        await base.StartAsync(cancellationToken);
    }

    private void PersistJobs()
    {
        _jobStore.UpdateAsync(current =>
        {
            var completed = _jobs.Values.Where(x => x.Status is not (FfmpegJobStatus.QUEUED or FfmpegJobStatus.RUNNING))
                .OrderByDescending(x => x.CreatedAtUtc);
            foreach (var job in completed.Skip(_opts.JobHistoryCap)) _jobs.TryRemove(job.JobId, out _);
            return _jobs.Values.OrderByDescending(x => x.CreatedAtUtc).ToList();
        }).GetAwaiter().GetResult();
    }
}
