using System.Text.Json;
using Jmaka.Api.Storage;

namespace Jmaka.Api.Services;

internal sealed class VideoLibrary(
    AtomicJsonFileStore<List<VideoHistoryItem>> history, string videoDir, string videoOutDir, ILogger logger)
{
    private const string DeleteMarker = ".jmaka-delete-";
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _retryAfter = [];

    private static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
        name.IndexOfAny(['/', '\\', ':', '\0']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    internal static string? ResolvePath(VideoHistoryItem item, string uploadDir, string outputDir)
    {
        if (!ValidName(item.StoredName) || string.IsNullOrWhiteSpace(item.RelativePath)) return null;
        var directory = item.Kind switch { "upload" => uploadDir, "processed" => outputDir, _ => null };
        if (directory is null) return null;
        var suffix = $"{Path.GetFileName(directory)}/{item.StoredName}";
        var relative = item.RelativePath.Replace('\\', '/');
        return relative == suffix || relative.EndsWith('/' + suffix, StringComparison.Ordinal)
            ? Path.Combine(directory, item.StoredName) : null;
    }

    // On startup the durable history determines which side of a pending deletion won.
    internal async Task RecoverInterruptedDeletesAsync()
    {
        var staged = new[] { videoDir, videoOutDir }.SelectMany(dir => Directory.EnumerateFiles(dir, $"*.mp4{DeleteMarker}*")).ToList();
        if (staged.Count == 0) return;
        var items = await history.ReadAsync();
        var referenced = items.Select(item => ResolvePath(item, videoDir, videoOutDir)).ToHashSet();
        foreach (var pending in staged)
        {
            var split = pending.LastIndexOf(DeleteMarker, StringComparison.Ordinal);
            if (split < 0 || !Guid.TryParseExact(pending.AsSpan(split + DeleteMarker.Length), "N", out _)) continue;
            var path = pending[..split];
            try
            {
                if (referenced.Contains(path)) File.Move(pending, path);
                else File.Delete(pending);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Unable to recover an interrupted deletion of {Name}", Path.GetFileName(path));
            }
        }
    }

    public async Task<List<VideoHistoryItem>> ReadAsync(CancellationToken ct)
    {
        await _refresh.WaitAsync(ct);
        try
        {
            var items = await history.ReadAsync(ct);
            foreach (var (path, retry) in _retryAfter)
                if (retry <= DateTimeOffset.UtcNow) _retryAfter.Remove(path);
            var pending = items.Where(x => x.AudioTrackCount is null || x.DurationSeconds <= 0).ToList();
            var known = items.Where(x => x.Kind == "processed").Select(x => x.StoredName).ToHashSet(StringComparer.Ordinal);
            foreach (var file in new DirectoryInfo(videoOutDir).EnumerateFiles("*.mp4"))
            {
                if (known.Contains(file.Name) || !file.Exists) continue;
                pending.Add(new VideoHistoryItem("processed", file.Name, file.Name, file.CreationTimeUtc,
                    file.Length, $"video-out/{file.Name}", 0));
            }

            var updates = new Dictionary<string, VideoHistoryItem>();
            foreach (var item in pending)
            {
                var path = ResolvePath(item, videoDir, videoOutDir);
                if (path is null || !File.Exists(path) || _retryAfter.ContainsKey(path)) continue;
                try
                {
                    var metadata = await MediaTools.GetVideoMetadataAsync(path, ct);
                    updates[path] = item with { DurationSeconds = metadata.DurationSeconds, AudioTrackCount = metadata.AudioTrackCount };
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException)
                {
                    logger.LogWarning(ex, "Unable to probe video metadata for {Name}", item.StoredName);
                    _retryAfter[path] = DateTimeOffset.UtcNow.AddMinutes(1);
                    updates[path] = item;
                }
            }
            if (updates.Count == 0) return items;

            // Probing runs outside the history lock. Merge only entries that still exist.
            return await history.UpdateIfChangedAsync(current =>
            {
                var changed = false;
                for (var i = 0; i < current.Count; i++)
                {
                    var path = ResolvePath(current[i], videoDir, videoOutDir);
                    if (path is null || !updates.Remove(path, out var updated) || updated == current[i]) continue;
                    current[i] = updated;
                    changed = true;
                }
                foreach (var (path, entry) in updates)
                {
                    if (entry.Kind != "processed" || !File.Exists(path)) continue;
                    current.Add(entry);
                    changed = true;
                }
                return changed;
            }, ct);
        }
        finally { _refresh.Release(); }
    }

    public async Task<IResult> DeleteAsync(string storedName, Func<string, bool> inUse, CancellationToken ct)
    {
        static IResult InvalidName() => Results.BadRequest(new { code = "invalid_video_name", error = "invalid storedName" });
        static IResult NotFound() => Results.NotFound(new { code = "video_not_found", error = "video not found" });
        if (!ValidName(storedName)) return InvalidName();

        // A completed export can be deleted by job URL before the first history refresh.
        if (File.Exists(Path.Combine(videoOutDir, storedName))) await ReadAsync(ct);

        IResult? rejected = null;
        VideoHistoryItem? removed = null;
        string? staged = null;
        string? path = null;
        var committed = false;
        try
        {
            await history.UpdateIfChangedAsync(items =>
            {
                ct.ThrowIfCancellationRequested();
                var index = items.FindIndex(x => x.StoredName == storedName);
                if (index < 0)
                {
                    rejected = NotFound();
                    return false;
                }
                removed = items[index];
                path = ResolvePath(removed, videoDir, videoOutDir);
                if (path is null || items.Count(x => string.Equals(x.StoredName, storedName, StringComparison.OrdinalIgnoreCase)) != 1)
                {
                    rejected = InvalidName();
                    return false;
                }
                lock (MediaTools.VideoFileGate)
                {
                    if (inUse(path))
                    {
                        rejected = Results.Conflict(new { code = "video_in_use", error = "video is in use" });
                        return false;
                    }
                    // Keep the file recoverable until the history replacement has committed.
                    var pending = $"{path}{DeleteMarker}{Guid.NewGuid():N}";
                    try
                    {
                        File.Move(path, pending);
                        staged = pending;
                    }
                    catch (FileNotFoundException)
                    {
                        rejected = NotFound();
                        return false;
                    }
                }
                items.RemoveAt(index);
                return true;
            }, CancellationToken.None);
            if (rejected is not null) return rejected;
            committed = true;
            File.Delete(staged!);
            return Results.Ok(new { ok = true, storedName });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete video {Name}", storedName);
            if (staged is not null)
            {
                try
                {
                    if (!committed) File.Move(staged, path!);
                    else await history.UpdateIfChangedAsync(items =>
                    {
                        File.Move(staged, path!);
                        if (items.Any(x => x.StoredName == storedName)) return false;
                        items.Add(removed!);
                        return true;
                    });
                }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(restoreError, "Could not restore video {Name} after failed deletion", storedName);
                }
            }
            if (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) is 32 or 33)
                return Results.Conflict(new { code = "video_file_locked", error = "video file is locked" });
            return Results.Json(new { code = "video_delete_failed", error = "could not delete video" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
