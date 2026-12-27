using System.Diagnostics;
using System.Text.Json;
using Jmaka.Api.Services;
using Jmaka.Api.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jmaka.Api.Tests;

[Collection("Video storage")]
public sealed class VideoLibraryTests : IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("jmaka-library-");
    private readonly string? _previousRoot = Environment.GetEnvironmentVariable("JMAKA_STORAGE_ROOT");
    private readonly AtomicJsonFileStore<List<VideoHistoryItem>> _history;
    private readonly VideoLibrary _library;
    private string FilePath(string name) => Path.Combine(_root.FullName, name);

    public VideoLibraryTests()
    {
        _history = new(FilePath("data/video-history.json"), static () => [],
            NullLogger<AtomicJsonFileStore<List<VideoHistoryItem>>>.Instance);
        _library = new(_history, _root.CreateSubdirectory("video").FullName, _root.CreateSubdirectory("video-out").FullName, NullLogger.Instance);
    }

    public Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable("JMAKA_STORAGE_ROOT", _root.FullName);
        return _history.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("JMAKA_STORAGE_ROOT", _previousRoot);
        _root.Delete(recursive: true);
        return Task.CompletedTask;
    }

    private static VideoHistoryItem Item(bool processed = false) => new(
        processed ? "processed" : "upload", "clip.mp4", "clip.mov", DateTimeOffset.UtcNow, 1,
        processed ? "video-out/clip.mp4" : "video/clip.mp4", 1, 0);

    private static void AssertError(IResult result, int status, string code)
    {
        Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        var json = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal(code, json.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Delete_RejectsAmbiguousNamesMismatchedPathsAndBusySources()
    {
        var item = Item();
        await File.WriteAllTextAsync(FilePath(item.RelativePath), "original");
        await _history.WriteAsync([item]);
        Task<IResult> Delete(string name) => _library.DeleteAsync(name, _ => false, default);
        AssertError(await Delete("../clip.mp4"), 400, "invalid_video_name");
        AssertError(await Delete(@"..\clip.mp4"), 400, "invalid_video_name");
        AssertError(await Delete("CLIP.mp4"), 404, "video_not_found");
        var busy = await _library.DeleteAsync(item.StoredName, path =>
        {
            Assert.True(Monitor.IsEntered(MediaTools.VideoFileGate));
            return MediaTools.SamePath(path, FilePath(item.RelativePath));
        }, default);
        AssertError(busy, 409, "video_in_use");
        Assert.Equal(item, Assert.Single(await _history.ReadAsync()));

        await _history.WriteAsync([item, Item(processed: true)]);
        AssertError(await Delete(item.StoredName), 400, "invalid_video_name");
        await _history.WriteAsync([item with { RelativePath = "video/different.mp4" }]);
        AssertError(await Delete(item.StoredName), 400, "invalid_video_name");
        Assert.Equal("original", await File.ReadAllTextAsync(FilePath(item.RelativePath)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_ConcurrentRefreshAndDoubleClick_CannotResurrectVideo(bool processed)
    {
        var item = Item(processed);
        await File.WriteAllTextAsync(FilePath(item.RelativePath), "published");
        await _history.WriteAsync([item]);
        Task<IResult> Delete() => _library.DeleteAsync(item.StoredName, _ => false, default);
        var refresh = _library.ReadAsync(default);
        var results = await Task.WhenAll(Delete(), Delete());
        await refresh;
        Assert.Equal([200, 404], results.Select(r => ((IStatusCodeHttpResult)r).StatusCode!.Value).Order());
        Assert.Empty(await _library.ReadAsync(default));
        Assert.Empty(await _history.ReadAsync());
        Assert.DoesNotContain(_root.GetFiles("*", SearchOption.AllDirectories), f => f.Directory!.Name != "data");
    }

    [Fact]
    public async Task Delete_MissingFileIsNotReportedAsSuccess()
    {
        var item = Item();
        await _history.WriteAsync([item]);
        AssertError(await _library.DeleteAsync(item.StoredName, _ => false, default), 404, "video_not_found");
        Assert.Equal(item, Assert.Single(await _history.ReadAsync()));
    }

    [Fact]
    public async Task Restart_RestoresUncommittedFileAndFinishesCommittedDeletion()
    {
        var item = Item();
        await _history.WriteAsync([item]);
        var upload = FilePath(item.RelativePath);
        var committed = FilePath($"video-out/done.mp4.jmaka-delete-{Guid.NewGuid():N}");
        var unrelated = FilePath("video-out/sample.mp4.jmaka-delete-backup");
        await File.WriteAllTextAsync($"{upload}.jmaka-delete-{Guid.NewGuid():N}", "restore");
        await File.WriteAllTextAsync(committed, "delete");
        await File.WriteAllTextAsync(unrelated, "keep");

        await _library.RecoverInterruptedDeletesAsync();

        Assert.Equal("restore", await File.ReadAllTextAsync(upload));
        Assert.False(File.Exists(committed));
        Assert.True(File.Exists(unrelated));
        Assert.Equal(item, Assert.Single(await _library.ReadAsync(default)));
    }

    [Fact]
    public async Task Delete_ReadOnlyWindowsFileRestoresNameAndEntryAfterFailedUnlink()
    {
        if (!OperatingSystem.IsWindows()) return;
        var item = Item();
        var path = FilePath(item.RelativePath);
        await File.WriteAllTextAsync(path, "contents");
        await _history.WriteAsync([item]);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            AssertError(await _library.DeleteAsync(item.StoredName, _ => false, default), 503, "video_delete_failed");
            Assert.Equal(item, Assert.Single(await _history.ReadAsync()));
            Assert.Equal("contents", await File.ReadAllTextAsync(path));
            Assert.Empty(_root.GetFiles("*.jmaka-delete-*", SearchOption.AllDirectories));
        }
        finally
        {
            foreach (var file in _root.GetFiles("*", SearchOption.AllDirectories))
                file.IsReadOnly = false;
        }
    }

    [Fact]
    public async Task Delete_FailedHistoryCommit_RestoresOriginal()
    {
        var item = Item(processed: true);
        await File.WriteAllTextAsync(FilePath(item.RelativePath), "contents");
        await _history.WriteAsync([item]);
        File.Delete(_history.BackupPath);
        Directory.CreateDirectory(_history.BackupPath);

        var result = await _library.DeleteAsync(item.StoredName, _ => false, default);

        AssertError(result, 503, "video_delete_failed");
        Assert.Equal("contents", await File.ReadAllTextAsync(FilePath(item.RelativePath)));
        Assert.Equal(item, Assert.Single(await _history.ReadAsync()));
    }

    [Fact]
    public async Task Delete_WindowsSharingViolation_PreservesFileAndHistoryDuringRetention()
    {
        if (!OperatingSystem.IsWindows()) return;
        var item = Item(processed: true) with { CreatedAt = DateTimeOffset.UtcNow.AddDays(-3) };
        var path = FilePath(item.RelativePath);
        await File.WriteAllTextAsync(path, "contents");
        await _history.WriteAsync([item]);
        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        AssertError(await _library.DeleteAsync(item.StoredName, _ => false, default), 409, "video_file_locked");
        var maintenance = new StorageMaintenanceService(NullLoggerFactory.Instance, _root.FullName, TimeSpan.FromDays(2), _ => false);
        await maintenance.RunMaintenanceAsync(default);
        Assert.Equal(item, Assert.Single(await _library.ReadAsync(default)));
        Assert.True(File.Exists(path));
    }

    [MediaFact]
    public async Task Delete_FindsPublishedResultBeforeFirstHistoryRefresh()
    {
        var path = FilePath("video-out/result.mp4");
        await CreateVideoAsync(path, audio: false);
        var response = await _library.DeleteAsync("result.mp4", _ => false, default);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        Assert.False(File.Exists(path));
        Assert.Empty(await _library.ReadAsync(default));
    }

    [MediaFact]
    public async Task History_PersistsLegacyAndProcessedMetadata_AndDistinguishesSilenceFromProbeFailure()
    {
        var original = Item() with { DurationSeconds = 99, AudioTrackCount = null };
        var output = FilePath("video-out/result.mp4");
        await CreateVideoAsync(FilePath(original.RelativePath), audio: true);
        await CreateVideoAsync(output, audio: false);
        await _history.WriteAsync([original]);
        Assert.Equal(0, await MediaTools.GetAudioTrackCountAsync(output, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaTools.GetAudioTrackCountAsync(FilePath("missing.mp4"), default));

        var items = await _library.ReadAsync(default);
        Assert.Equal(2, items.Count);
        Assert.Equal(2, items.Single(x => x.Kind == "upload").AudioTrackCount);
        Assert.Equal(0, items.Single(x => x.Kind == "processed").AudioTrackCount);
        Assert.All(items, item => Assert.InRange(item.DurationSeconds, 1.4, 1.6));
        Assert.Equal(items, await _history.ReadAsync());
        var backup = await File.ReadAllTextAsync(_history.BackupPath);
        Assert.Equal(items, await _library.ReadAsync(default));
        Assert.Equal(backup, await File.ReadAllTextAsync(_history.BackupPath));
    }

    [MediaFact]
    public async Task Normalize_UsesPublishedDurationAndRetainsBothTracks()
    {
        var input = FilePath("data/input.mov");
        await CreateVideoAsync(input, audio: true);
        using var queue = new UploadNormalizeQueueService(NullLogger<UploadNormalizeQueueService>.Instance, NullLoggerFactory.Instance, null!);
        await queue.StartAsync(default);
        try
        {
            var job = queue.Enqueue("user.mov", input, "clip.mp4", FilePath("video/clip.mp4"), 99)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (job.Status is UploadNormalizeJobStatus.QUEUED or UploadNormalizeJobStatus.RUNNING)
                await Task.Delay(20, timeout.Token);
            Assert.Equal(UploadNormalizeJobStatus.SUCCEEDED, job.Status);
            var item = Assert.Single(await _history.ReadAsync());
            Assert.Equal(2, item.AudioTrackCount);
            Assert.Equal(2, await MediaTools.GetAudioTrackCountAsync(job.OutputPath, default));
            Assert.InRange(item.DurationSeconds, 1.4, 1.6);
            Assert.Equal(item.DurationSeconds, job.DurationSeconds);
        }
        finally { await queue.StopAsync(default); }
    }

    private static async Task CreateVideoAsync(string path, bool audio)
    {
        var args = new List<string> { "-v", "error", "-f", "lavfi", "-i", "color=c=red:size=80x80:rate=12:d=1.5" };
        if (audio) args.AddRange(["-f", "lavfi", "-i", "sine=frequency=440:duration=1.5", "-map", "0:v:0", "-map", "1:a", "-map", "1:a", "-c:a", "aac"]);
        args.AddRange(["-c:v", "libx264", "-threads", "1", path]);
        var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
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
