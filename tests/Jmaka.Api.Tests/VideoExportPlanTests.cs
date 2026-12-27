using System.Text.Json;
using Jmaka.Api.Services;
using Xunit;

namespace Jmaka.Api.Tests;

public sealed class VideoExportPlanTests
{
    private static VideoProcessRequest Request => JsonSerializer.Deserialize<VideoProcessRequest>(
        """{"StoredName":"source.mp4","OutputWidth":1280,"OutputAspectRatio":1.7777777777777777,"TargetSizeMb":10}""")!;

    [Theory]
    [InlineData(0, 1280, 720, 24)]
    [InlineData(8192, 1280, 720, 24)]
    [InlineData(700, 854, 480, 20)]
    public void SegmentCountDoesNotChangeTheProfile(int availableMb, int width, int height, int fps)
    {
        var request = Request with { SourceClips = [new("source.mp4", null, null, [new(0, 1), new(1.5, 2), new(2.4, 3)])] };
        var plan = VideoExportPlan.Create(request, [(3, 1)], EncodingMode.BALANCED, new(), availableMb);
        Assert.True(plan.CanExport);
        Assert.Equal((width, height, fps), (plan.Width, plan.Height, plan.Fps));
        Assert.Equal(2.1, plan.DurationSeconds, 6);
        Assert.Equal((int)Math.Round(2.1 * fps), plan.Timeline.Sum(s => s.Frames));
    }

    [Fact]
    public void InsufficientBudgetIsRejectedBeforeEncoding()
    {
        var tooSmall = VideoExportPlan.Create(Request, [(420, 1)], EncodingMode.BALANCED, new(), 8192);
        Assert.False(tooSmall.CanExport);
        Assert.Equal("video_size_limit_too_small", tooSmall.Error);
        Assert.True(tooSmall.MinimumSizeMb > 10);
        var bigger = VideoExportPlan.Create(Request with { TargetSizeMb = 20 }, [(420, 1)], EncodingMode.BALANCED, new(), 8192);
        Assert.True(bigger.CanExport);
        Assert.InRange(bigger.EstimatedSizeMb, bigger.MinimumSizeMb, 20);
        Assert.True((bigger.AudioKbps + bigger.VideoKbps) * 125d * 420 < bigger.LimitBytes);
    }

    [Fact]
    public void PerClipAudioAndSpeedDetermineTheCombinedBudget()
    {
        var request = Request with
        {
            OutputAspectRatio = 9d / 16,
            SourceClips = [new("a.mp4", 1, 3, null, Speed: 0.5, AudioTrack: 1), new("b.mp4", 2, 3, null, Speed: 2, AudioTrack: -1)]
        };
        var plan = VideoExportPlan.Create(request, [(3, 2), (3, 0)], EncodingMode.BALANCED, new(), 8192);
        Assert.Equal((720, 1280, 4.5), (plan.Width, plan.Height, plan.DurationSeconds));
        Assert.True(plan.HasAudio);
        Assert.Equal(new[] { 1, -1 }, plan.Timeline.Select(x => x.Track));
        var invalid = VideoExportPlan.Create(request, [(3, 1), (3, 0)], EncodingMode.BALANCED, new(), 8192);
        Assert.Equal("video_audio_track_unavailable", invalid.Error);
        var muted = VideoExportPlan.Create(request, [(3, 2), (3, 0)], EncodingMode.VIDCOV, new(), 8192);
        Assert.Equal((404, 720, 1.5), (muted.Width, muted.Height, muted.TargetSizeMb));
        Assert.False(muted.HasAudio);
        Assert.DoesNotContain("Timeline", JsonSerializer.Serialize(plan));
    }

    [Fact]
    public void InvalidSegmentDoesNotSilentlyExportEntireSource()
    {
        var request = Request with { Segments = [new(4, 5)] };
        var plan = VideoExportPlan.Create(request, [(3, 1)], EncodingMode.BALANCED, new(), 8192);
        Assert.Equal("video_invalid_segments", plan.Error);
    }

    [Fact]
    public void WindowsReadsAvailablePhysicalRamWithoutExternalUtilities()
    {
        if (OperatingSystem.IsWindows()) Assert.True(FfmpegJobQueueService.ReadAvailableRamMb() > 0);
    }
}
