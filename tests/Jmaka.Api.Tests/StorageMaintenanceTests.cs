using Jmaka.Api.Services;
using Jmaka.Api.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jmaka.Api.Tests;

public sealed class StorageMaintenanceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jmaka-retention-").FullName;
    private readonly DateTimeOffset _old = DateTimeOffset.UtcNow.AddDays(-2);

    [Fact]
    public async Task Retention_ProtectsActiveJobsAndTheirHistoryUntilCompletion()
    {
        var source = CreateOldFile("video", "clip.mp4");
        var upload = CreateOldFile("video", "pending.upload.mov");
        var privateUpload = CreateOldFile("data", $"{Guid.NewGuid():N}.upload.mp4");
        var output = CreateOldFile("video-out", "clip.mp4.part");
        var log = CreateOldFile("video-out", $"pass-{Guid.NewGuid():N}-0.log.mbtree");
        var workingDir = Path.Combine("video-out", $"tmp-{Guid.NewGuid():N}");
        var segment = CreateOldFile(workingDir, "part-000.ts");
        var mkv = CreateOldFile(workingDir, "part-001.mkv");
        var active = new HashSet<string> { source, upload, privateUpload, output, log, Path.GetDirectoryName(segment)! };
        var service = new StorageMaintenanceService(NullLoggerFactory.Instance, _root, TimeSpan.FromDays(1), active.Contains);
        var history = await CreateHistoryAsync();
        await history.WriteAsync([new VideoHistoryItem("upload", "clip.mp4", "clip.mp4", _old, 1, "video/clip.mp4", 1)]);

        await service.RunMaintenanceAsync(default);
        Assert.Single(await history.ReadAsync());
        foreach (var path in new[] { source, upload, privateUpload, output, log, segment, mkv }) Assert.True(File.Exists(path));

        active.Clear();
        await service.RunMaintenanceAsync(default);
        Assert.Empty(await history.ReadAsync());
        foreach (var path in new[] { source, upload, privateUpload, output, log, segment, mkv }) Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(Path.GetDirectoryName(segment)));
    }

    [Fact]
    public async Task Retention_OnlyDeletesExpiredGeneratedFiles()
    {
        var unowned = CreateOldFile("video", "notes.txt");
        var unrelated = CreateOldFile(Path.Combine("video-out", "tmp-archive"), "part-000.ts");
        var orphan = CreateOldFile("video-out", "old.mp4");
        var preview = CreateOldFile("edits-preview", "old.jpg");
        var retained = CreateOldFile("video-out", "current.mp4");
        var history = await CreateHistoryAsync();
        await history.WriteAsync([new VideoHistoryItem("processed", "current.mp4", "current.mp4", DateTimeOffset.UtcNow, 1, "video-out/current.mp4", 1)]);
        var service = new StorageMaintenanceService(NullLoggerFactory.Instance, _root, TimeSpan.FromDays(1), _ => false);

        await service.RunMaintenanceAsync(default);

        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(preview));
        Assert.True(File.Exists(unowned));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(retained));
        Assert.Single(await history.ReadAsync());
    }

    private async Task<AtomicJsonFileStore<List<VideoHistoryItem>>> CreateHistoryAsync()
    {
        var history = new AtomicJsonFileStore<List<VideoHistoryItem>>(
            Path.Combine(_root, "data", "video-history.json"), static () => [],
            NullLogger<AtomicJsonFileStore<List<VideoHistoryItem>>>.Instance);
        await history.InitializeAsync();
        return history;
    }

    private string CreateOldFile(string folder, string name)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, folder));
        var path = Path.Combine(directory.FullName, name);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, _old.UtcDateTime);
        directory.LastWriteTimeUtc = _old.UtcDateTime;
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
