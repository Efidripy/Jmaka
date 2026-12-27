using Jmaka.Api.Storage;

namespace Jmaka.Api.Services;

internal sealed class StorageMaintenanceService : BackgroundService
{
    private readonly ILogger<StorageMaintenanceService> _logger;
    private readonly AtomicJsonFileStore<List<VideoHistoryItem>> _videoHistory;
    private readonly string _videoDir;
    private readonly string _dataDir;
    private readonly string _videoOutDir;
    private readonly string _editsPreviewDir;
    private readonly TimeSpan _retention;
    private readonly Func<string, bool> _isPathInUse;

    public StorageMaintenanceService(
        ILoggerFactory loggerFactory,
        IWebHostEnvironment environment,
        IFfmpegJobQueue processing,
        IUploadNormalizeQueue uploads)
        : this(
            loggerFactory,
            Environment.GetEnvironmentVariable("JMAKA_STORAGE_ROOT") is { } root && !string.IsNullOrWhiteSpace(root)
                ? root : environment.ContentRootPath,
            TimeSpan.FromHours(int.TryParse(Environment.GetEnvironmentVariable("JMAKA_RETENTION_HOURS"), out var hours) && hours > 0 ? hours : 48),
            path => processing.IsPathInUse(path) || uploads.IsPathInUse(path))
    {
    }

    internal StorageMaintenanceService(ILoggerFactory loggerFactory, string root, TimeSpan retention, Func<string, bool> isPathInUse)
    {
        _logger = loggerFactory.CreateLogger<StorageMaintenanceService>();
        _retention = retention;
        _isPathInUse = isPathInUse;
        _videoDir = Path.Combine(root, "video");
        _dataDir = Path.Combine(root, "data");
        _videoOutDir = Path.Combine(root, "video-out");
        _editsPreviewDir = Path.Combine(root, "edits-preview");
        _videoHistory = new AtomicJsonFileStore<List<VideoHistoryItem>>(
            Path.Combine(_dataDir, "video-history.json"),
            static () => [],
            loggerFactory.CreateLogger<AtomicJsonFileStore<List<VideoHistoryItem>>>());
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _videoHistory.InitializeAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            try { await RunMaintenanceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { _logger.LogError(exception, "Storage retention pass failed"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RunMaintenanceAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - _retention;
        var retained = await _videoHistory.UpdateIfChangedAsync(items => items.RemoveAll(item =>
        {
            if (item.CreatedAt >= cutoff) return false;
            var path = VideoLibrary.ResolvePath(item, _videoDir, _videoOutDir);
            return path is not null && TryDeleteUnused(path);
        }) > 0, ct);

        var referencedVideo = new HashSet<string>(
            retained.Where(x => !string.Equals(x.Kind, "processed", StringComparison.OrdinalIgnoreCase)).Select(x => Path.GetFileName(x.StoredName)),
            StringComparer.OrdinalIgnoreCase);
        var referencedOutput = new HashSet<string>(
            retained.Where(x => string.Equals(x.Kind, "processed", StringComparison.OrdinalIgnoreCase)).Select(x => Path.GetFileName(x.StoredName)),
            StringComparer.OrdinalIgnoreCase);
        DeleteOldFiles(_videoDir, cutoff, name => name.Contains(".upload.", StringComparison.OrdinalIgnoreCase) ||
            IsTemporary(name) || (name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && !referencedVideo.Contains(name)));
        DeleteOldFiles(_videoOutDir, cutoff, name => IsTemporary(name) ||
            (name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && !referencedOutput.Contains(name)));
        DeleteOldFiles(_editsPreviewDir, cutoff, name => name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase));
        DeleteOldFiles(_dataDir, cutoff, name => name.Length > 40 && Guid.TryParseExact(name.AsSpan(0, 32), "N", out _)
            && name.AsSpan(32).StartsWith(".upload.", StringComparison.Ordinal));
        DeleteOldConcatDirectories(cutoff);
    }

    private void DeleteOldConcatDirectories(DateTimeOffset cutoff)
    {
        if (!Directory.Exists(_videoOutDir)) return;
        foreach (var directory in new DirectoryInfo(_videoOutDir).EnumerateDirectories("tmp-*"))
        {
            if (!Guid.TryParseExact(directory.Name.AsSpan(4), "N", out _) ||
                directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                directory.LastWriteTimeUtc >= cutoff.UtcDateTime || _isPathInUse(directory.FullName)) continue;
            try
            {
                DeleteOldFiles(directory.FullName, cutoff, name => name is "concat-list.txt" or "concat.ts" ||
                    (name.StartsWith("part-", StringComparison.Ordinal) && Path.GetExtension(name) is ".ts" or ".mkv"));
                if (!directory.EnumerateFileSystemInfos().Any()) directory.Delete();
            }
            catch (Exception exception) { _logger.LogWarning(exception, "Failed to clean up temporary directory {Path}", directory.FullName); }
        }
    }

    private void DeleteOldFiles(string directory, DateTimeOffset cutoff, Func<string, bool> predicate)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if (predicate(Path.GetFileName(path)) && File.GetLastWriteTimeUtc(path) < cutoff.UtcDateTime)
                    TryDeleteUnused(path);
            }
            catch (Exception exception) { _logger.LogWarning(exception, "Failed to inspect retention candidate {Path}", path); }
        }
    }

    private static bool IsTemporary(string name)
    {
        return name.Contains(".tmp", StringComparison.OrdinalIgnoreCase)
            || name.Contains("passlog", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("pass-", StringComparison.Ordinal) && name.Length > 37
                && Guid.TryParseExact(name.AsSpan(5, 32), "N", out _) && name[37..] is "-0.log" or "-0.log.mbtree")
            || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryDeleteUnused(string path)
    {
        lock (MediaTools.VideoFileGate)
        {
            if (_isPathInUse(path)) return false;
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "Failed to delete expired file {Path}", path);
                return false;
            }
        }
    }
}
