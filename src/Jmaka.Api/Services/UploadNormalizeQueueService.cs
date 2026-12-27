using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Jmaka.Api.Storage;

namespace Jmaka.Api.Services;

internal enum UploadNormalizeJobStatus { QUEUED, RUNNING, SUCCEEDED, FAILED, CANCELED }

internal sealed class UploadNormalizeJobState
{
    public Guid JobId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset TtlAtUtc { get; set; }
    public string OriginalName { get; set; } = string.Empty;
    public string UploadTempPath { get; set; } = string.Empty;
    public string StoredName { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
    public UploadNormalizeJobStatus Status { get; set; }
    public int ProgressPercent { get; set; }
    public string? Error { get; set; }
    public string? RelativePath { get; set; }
    public long? Size { get; set; }
}

internal interface IUploadNormalizeQueue
{
    UploadNormalizeJobState? Enqueue(string originalName, string uploadTempPath, string storedName, string outputPath, double durationSeconds);
    UploadNormalizeJobState? Get(Guid jobId);
    bool Cancel(Guid jobId);
    bool IsPathInUse(string path);
}

internal sealed class UploadNormalizeQueueService : BackgroundService, IUploadNormalizeQueue
{
    private const int QueueCapacity = 8;
    private const int MaxErrorChars = 32 * 1024;
    private readonly ILogger<UploadNormalizeQueueService> _logger;
    private readonly Channel<Guid> _queue = Channel.CreateBounded<Guid>(new BoundedChannelOptions(QueueCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false
    });
    private readonly ConcurrentDictionary<Guid, UploadNormalizeJobState> _jobs = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly AtomicJsonFileStore<List<UploadNormalizeJobState>> _jobStore;
    private readonly AtomicJsonFileStore<List<VideoHistoryItem>> _historyStore;
    private readonly object _admissionGate = new();

    public UploadNormalizeQueueService(
        ILogger<UploadNormalizeQueueService> logger,
        ILoggerFactory loggerFactory,
        IWebHostEnvironment environment)
    {
        _logger = logger;
        var storageRoot = Environment.GetEnvironmentVariable("JMAKA_STORAGE_ROOT");
        if (string.IsNullOrWhiteSpace(storageRoot)) storageRoot = environment.ContentRootPath;
        var dataDir = Path.Combine(storageRoot, "data");
        Directory.CreateDirectory(dataDir);
        _jobStore = new AtomicJsonFileStore<List<UploadNormalizeJobState>>(
            Path.Combine(dataDir, "upload-normalize-jobs.json"),
            static () => [],
            loggerFactory.CreateLogger<AtomicJsonFileStore<List<UploadNormalizeJobState>>>());
        _historyStore = new AtomicJsonFileStore<List<VideoHistoryItem>>(
            Path.Combine(dataDir, "video-history.json"),
            static () => [],
            loggerFactory.CreateLogger<AtomicJsonFileStore<List<VideoHistoryItem>>>());
    }

    public UploadNormalizeJobState? Enqueue(
        string originalName,
        string uploadTempPath,
        string storedName,
        string outputPath,
        double durationSeconds)
    {
        lock (_admissionGate)
        {
            var activeCount = _jobs.Values.Count(x => x.Status is UploadNormalizeJobStatus.QUEUED or UploadNormalizeJobStatus.RUNNING);
            if (activeCount >= QueueCapacity) return null;
            var now = DateTimeOffset.UtcNow;
            var job = new UploadNormalizeJobState
            {
                JobId = Guid.NewGuid(),
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                TtlAtUtc = now.AddHours(6),
                OriginalName = originalName,
                UploadTempPath = uploadTempPath,
                StoredName = storedName,
                OutputPath = outputPath,
                DurationSeconds = durationSeconds,
                Status = UploadNormalizeJobStatus.QUEUED
            };
            _jobs[job.JobId] = job;
            if (!_queue.Writer.TryWrite(job.JobId))
            {
                _jobs.TryRemove(job.JobId, out _);
                return null;
            }
            try { PersistJobs(); }
            catch
            {
                _jobs.TryRemove(job.JobId, out _);
                throw;
            }
            return job;
        }
    }

    public UploadNormalizeJobState? Get(Guid jobId) => _jobs.TryGetValue(jobId, out var job) ? job : null;

    public bool IsPathInUse(string path) => _jobs.Values.Any(job =>
        job.Status is UploadNormalizeJobStatus.QUEUED or UploadNormalizeJobStatus.RUNNING &&
        (MediaTools.SamePath(job.UploadTempPath, path) || MediaTools.SamePath(job.OutputPath, path) ||
         MediaTools.SamePath(job.OutputPath + ".part", path) || MediaTools.SamePath(job.OutputPath + ".timing.part", path)));

    public bool Cancel(Guid jobId)
    {
        lock (_admissionGate)
        {
            if (!_jobs.TryGetValue(jobId, out var job)) return false;
            var queued = job.Status == UploadNormalizeJobStatus.QUEUED;
            if (!queued && (job.Status != UploadNormalizeJobStatus.RUNNING || !_running.ContainsKey(jobId))) return false;
            job.Status = UploadNormalizeJobStatus.CANCELED;
            job.Error = "canceled_by_user";
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            if (queued) TryDelete(job.UploadTempPath);
            else _running[jobId].Cancel();
            PersistJobs();
            return true;
        }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await _jobStore.InitializeAsync(cancellationToken);
        await _historyStore.InitializeAsync(cancellationToken);
        var persisted = await _jobStore.ReadAsync(cancellationToken);
        foreach (var job in persisted.OrderBy(x => x.CreatedAtUtc))
        {
            _jobs[job.JobId] = job;
            if (job.Status == UploadNormalizeJobStatus.QUEUED && job.TtlAtUtc > DateTimeOffset.UtcNow &&
                _queue.Writer.TryWrite(job.JobId)) continue;
            if (job.Status is UploadNormalizeJobStatus.RUNNING or UploadNormalizeJobStatus.QUEUED)
            {
                job.Error = job.Status == UploadNormalizeJobStatus.RUNNING ? "service_restarted" :
                    job.TtlAtUtc <= DateTimeOffset.UtcNow ? "job_expired" : "queue_full";
                job.Status = UploadNormalizeJobStatus.FAILED;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                TryDelete(job.UploadTempPath);
                TryDelete(job.OutputPath + ".part");
                TryDelete(job.OutputPath + ".timing.part");
            }
        }
        await PersistJobsAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var jobId in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            UploadNormalizeJobState? job;
            lock (_admissionGate)
            {
                if (!_jobs.TryGetValue(jobId, out job) || job.Status != UploadNormalizeJobStatus.QUEUED) continue;
                if (job.TtlAtUtc <= DateTimeOffset.UtcNow)
                {
                    job.Status = UploadNormalizeJobStatus.FAILED;
                    job.Error = "job_expired";
                    TryDelete(job.UploadTempPath);
                    PersistJobs();
                    continue;
                }
                _running[jobId] = linked;
                job.Status = UploadNormalizeJobStatus.RUNNING;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            }
            await ExecuteJobAsync(job, linked.Token);
            await PersistJobsAsync(CancellationToken.None);
        }
    }

    private async Task ExecuteJobAsync(UploadNormalizeJobState job, CancellationToken ct)
    {
        var partPath = job.OutputPath + ".part";
        var correctedPath = job.OutputPath + ".timing.part";
        var published = false;
        try
        {
            await PersistJobsAsync(ct);
            // Some raw WebM/MKV streams have no declared duration. In that case the encoded picture sets the boundary.
            var source = await MediaTools.ReadVideoTimingAsync(job.UploadTempPath, ct, allowMissingDuration: true);
            var args = new List<string>
            {
                "-y", "-nostdin", "-progress", "pipe:2", "-nostats", "-copyts", "-i", job.UploadTempPath,
                "-map", "0:v:0", "-c:v", "libx264", "-preset", "superfast",
                "-crf", "24", "-pix_fmt", "yuv420p", "-vf", "setpts=PTS-STARTPTS,scale=trunc(iw/2)*2:trunc(ih/2)*2"
            };
            // FFmpeg 8 can stall when encoding video while padding a delayed track from the same input.
            if (source.Duration > 0 && source.AudioTracks.Count == 1 && source.IsAligned(source.AudioTracks[0]))
                args.AddRange(["-map", "0:a:0", "-c:a", "aac", "-b:a", "96k"]);
            args.AddRange(["-movflags", "+faststart", "-f", "mp4", partPath]);
            var result = await RunAsync("ffmpeg", args, job, ct);
            if (!result.Success || !File.Exists(partPath)) throw new InvalidOperationException(result.Error ?? "ffmpeg normalize failed");
            var timing = await MediaTools.ReadVideoTimingAsync(partPath, ct);
            if (timing.AudioTracks.Count != source.AudioTracks.Count || !timing.AudioTracks.All(timing.IsAligned))
            {
                // Reuse the encoded picture and align each original track to its actual duration.
                var correction = new[]
                {
                    "-y", "-nostdin", "-progress", "pipe:2", "-nostats", "-copyts", "-i", partPath, "-i", job.UploadTempPath,
                    "-map", "0:v:0", "-map", "1:a?", "-c:v", "copy", "-af", MediaTools.AlignAudio(source.Start, timing.Duration),
                    "-c:a", "aac", "-b:a", "96k", "-movflags", "+faststart", "-f", "mp4", correctedPath
                };
                result = await RunAsync("ffmpeg", correction, job, ct);
                if (!result.Success) throw new InvalidOperationException(result.Error ?? "ffmpeg audio alignment failed");
                timing = await MediaTools.ReadVideoTimingAsync(correctedPath, ct);
                if (timing.AudioTracks.Count != source.AudioTracks.Count || !timing.AudioTracks.All(timing.IsAligned))
                    throw new InvalidDataException("Normalized audio does not match the video timeline.");
                File.Move(correctedPath, partPath, overwrite: true);
            }
            var outputSize = new FileInfo(partPath).Length;
            job.DurationSeconds = timing.Duration;
            lock (_admissionGate)
            {
                ct.ThrowIfCancellationRequested();
                _running.TryRemove(job.JobId, out _);
                File.Move(partPath, job.OutputPath);
                published = true;
            }
            var relativePath = $"video/{job.StoredName}";
            await _historyStore.UpdateAsync(items =>
            {
                items.Add(new VideoHistoryItem("upload", job.StoredName, job.OriginalName, DateTimeOffset.UtcNow,
                    outputSize, relativePath, job.DurationSeconds, timing.AudioTracks.Count));
                return items;
            }, ct);
            job.ProgressPercent = 100;
            job.RelativePath = relativePath;
            job.Size = outputSize;
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            job.Status = UploadNormalizeJobStatus.SUCCEEDED;
        }
        catch (OperationCanceledException)
        {
            job.Status = UploadNormalizeJobStatus.CANCELED;
            job.Error = "canceled";
        }
        catch (Exception exception)
        {
            job.Status = UploadNormalizeJobStatus.FAILED;
            job.Error = "video_normalization_failed";
            _logger.LogError(exception, "Video upload normalization failed for {JobId}", job.JobId);
        }
        finally
        {
            lock (_admissionGate) _running.TryRemove(job.JobId, out _);
            if (published && job.Status != UploadNormalizeJobStatus.SUCCEEDED) TryDelete(job.OutputPath);
            TryDelete(partPath);
            TryDelete(correctedPath);
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            TryDelete(job.UploadTempPath);
        }
    }

    private static async Task<(bool Success, string? Error)> RunAsync(string fileName, IEnumerable<string> args, UploadNormalizeJobState job, CancellationToken ct)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(fileName) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var idle = MediaTools.IdleTimeout();
        timeout.CancelAfter(idle);
        using var registration = timeout.Token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch { } });
        long lastMicros = -1;
        var error = new StringBuilder();
        while (await process.StandardError.ReadLineAsync() is { } line)
        {
            if (error.Length < MaxErrorChars) error.AppendLine(line[..Math.Min(line.Length, MaxErrorChars - error.Length)]);
            if (!line.StartsWith("out_time_ms=", StringComparison.Ordinal) ||
                !long.TryParse(line[12..], CultureInfo.InvariantCulture, out var micros) || micros <= lastMicros) continue;
            lastMicros = micros;
            timeout.CancelAfter(idle);
            if (job.DurationSeconds > 0)
                job.ProgressPercent = Math.Clamp((int)Math.Round(micros / 1_000_000d / job.DurationSeconds * 100d), 0, 99);
        }
        await process.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested) throw new TimeoutException("Video normalization stopped making progress.");
        return (process.ExitCode == 0, error.Length == 0 ? null : error.ToString());
    }

    private void PersistJobs() => PersistJobsAsync(CancellationToken.None).GetAwaiter().GetResult();

    private Task PersistJobsAsync(CancellationToken ct) => _jobStore.UpdateAsync(current =>
    {
        var completed = _jobs.Values.Where(x => x.Status is not (UploadNormalizeJobStatus.QUEUED or UploadNormalizeJobStatus.RUNNING))
            .OrderByDescending(x => x.CreatedAtUtc);
        foreach (var job in completed.Where((x, index) => index >= 200 || x.TtlAtUtc <= DateTimeOffset.UtcNow))
            _jobs.TryRemove(job.JobId, out _);
        return _jobs.Values.ToList();
    }, ct);

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
}
