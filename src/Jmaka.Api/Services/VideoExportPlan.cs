namespace Jmaka.Api.Services;

internal sealed record VideoExportPlan
{
    public bool CanExport => Error is null;
    public string? Error { get; init; }
    public string Profile { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int Fps { get; init; }
    public int VideoKbps { get; init; }
    public int AudioKbps { get; init; }
    public double DurationSeconds { get; init; }
    public double EstimatedSizeMb { get; init; }
    public double TargetSizeMb { get; init; }
    public double MinimumSizeMb { get; init; }
    public bool HasAudio => AudioKbps > 0;

    // Only the estimate is persisted and returned to the browser. Rebuild the timeline from the actual files at start.
    internal sealed record Segment(int Input, VideoProcessClip? Clip, double Start, double Length, double Speed, int Track)
    {
        public int Frames { get; set; }
    }

    internal List<Segment> Timeline { get; init; } = [];
    internal EncodingMode Mode { get; init; }
    internal bool LowMemory { get; init; }
    internal int ViewportWidth { get; init; }
    internal int ViewportHeight { get; init; }
    internal (int X, int Y, int Width, int Height) LegacyCrop { get; init; }
    internal long LimitBytes => (long)(TargetSizeMb * 1024 * 1024);

    internal static VideoExportPlan Create(
        VideoProcessRequest request, IReadOnlyList<(double DurationSeconds, int AudioTrackCount)> sources,
        EncodingMode requested, FfmpegQueueOptions options, int availableRamMb)
    {
        var vidcov = requested == EncodingMode.VIDCOV;
        var limit = request.TargetSizeMb > 0 ? Math.Clamp(request.TargetSizeMb, 0.1, 2048) : 10;
        if (vidcov) limit = Math.Min(1.5, limit);
        VideoExportPlan Reject(string error) => new() { TargetSizeMb = limit, Error = error };
        if (sources.Count == 0) return Reject("video_duration_unavailable");

        var timeline = new List<Segment>();
        for (var i = 0; i < sources.Count; i++)
        {
            var (duration, count) = sources[i];
            if (!double.IsFinite(duration) || duration <= 0) return Reject("video_duration_unavailable");
            var clip = request.SourceClips is { } clips && i < clips.Length ? clips[i] : null;
            var speed = clip?.Speed ?? request.Speed ?? 1;
            if (!double.IsFinite(speed) || speed is < 0.25 or > 2) return Reject("video_invalid_segments");
            var track = vidcov || request.MuteAudio == true ? -1 : clip?.AudioTrack ?? 0;
            if (track < -1 || (count >= 0 && track >= count && (track > 0 || count > 0)))
                return Reject("video_audio_track_unavailable");
            if (count == 0) track = -1;

            var segments = clip?.Segments;
            if (sources.Count == 1 && (request.OutputAspectRatio is null || segments is not { Length: > 0 }) &&
                request.Segments is { Length: > 0 }) segments = request.Segments;
            if (segments is not { Length: > 0 })
            {
                var start = clip?.TrimStartSec ?? (sources.Count == 1 ? request.TrimStartSec : null) ?? 0;
                var end = clip?.TrimEndSec ?? (sources.Count == 1 ? request.TrimEndSec : null) ?? duration;
                segments = [new(start, end)];
            }
            if (segments.Any(x => x is null)) return Reject("video_invalid_segments");
            foreach (var segment in segments.OrderBy(x => x.StartSec))
            {
                var start = Math.Clamp(segment.StartSec, 0, duration);
                var end = Math.Clamp(segment.EndSec, 0, duration);
                if (!double.IsFinite(end - start) || end - start < Math.Min(0.05, duration) - 1e-8)
                    return Reject("video_invalid_segments");
                timeline.Add(new(i, clip, start, end - start, speed, track));
            }
        }

        var seconds = timeline.Sum(x => x.Length / x.Speed);
        var ramKnown = options.EnableRamBasedFallback && availableRamMb > 0;
        var usableRam = Math.Max(0, availableRamMb - options.RamSafetyMarginMb);
        var mode = vidcov ? EncodingMode.ULTRA_SAFE : requested;
        if (mode == EncodingMode.MAX_QUALITY && ramKnown && usableRam < options.MinAvailableRamMbFor720p2Pass)
            mode = EncodingMode.BALANCED;
        var lowMemory = mode == EncodingMode.BALANCED && ramKnown && usableRam < options.MinAvailableRamMbFor720pAny;
        var shortClip = seconds <= 90;
        var fps = lowMemory ? (shortClip ? 20 : 15) : 24;

        // Round cumulative boundaries, so frame rounding does not accumulate over a long edit.
        double elapsed = 0;
        var frames = 0;
        foreach (var segment in timeline)
        {
            elapsed += segment.Length / segment.Speed;
            segment.Frames = Math.Max(1, (int)Math.Round(elapsed * fps) - frames);
            frames += segment.Frames;
        }

        var maxSide = mode == EncodingMode.ULTRA_SAFE ? 720 : lowMemory ? (shortClip ? 854 : 640) : 1280;
        var side = request.OutputWidth > 0 ? Math.Clamp(request.OutputWidth, 2, maxSide) & ~1 : maxSide;
        var ratio = Math.Clamp(request.OutputAspectRatio ?? (16d / 9), 0.1, 10);
        var width = ratio >= 1 ? side : Even(side * ratio);
        var height = ratio >= 1 ? Even(side / ratio) : side;
        var viewportWidth = width;
        var viewportHeight = height;
        var crop = (X: 0, Y: 0, Width: width, Height: height);
        if (request.OutputAspectRatio is null)
        {
            // Previous clients sent a second crop relative to an already filled 16:9 viewport.
            crop.Width = Math.Max(2, (int)Math.Round(width * Math.Clamp(request.CropW ?? 1, 0.05, 1)) & ~1);
            crop.Height = Math.Max(2, (int)Math.Round(height * Math.Clamp(request.CropH ?? 1, 0.05, 1)) & ~1);
            crop.X = Math.Clamp((int)Math.Round(width * (request.CropX ?? 0)), 0, width - crop.Width);
            crop.Y = Math.Clamp((int)Math.Round(height * (request.CropY ?? 0)), 0, height - crop.Height);
            var aspect = (double)crop.Width / crop.Height;
            if (aspect < (1 + 9d / 16) / 2) (width, height) = (height, width);
            else if (aspect <= (1 + 16d / 9) / 2) width = height = Math.Min(side, 960);
        }

        var audioKbps = !timeline.Any(x => x.Track >= 0) ? 0 : mode == EncodingMode.MAX_QUALITY ? 128 : lowMemory ? 80 : 96;
        var minVideoKbps = vidcov ? 60 : mode == EncodingMode.ULTRA_SAFE ? 120 : 180;
        var qualityKbps = mode switch
        {
            EncodingMode.MAX_QUALITY => 1600,
            EncodingMode.ULTRA_SAFE => 700,
            _ => lowMemory ? (shortClip ? 900 : 550) : 1100
        };

        // FFmpeg uses decimal kbit/s. Reserve MP4 headers plus rate-control and sample-table overhead.
        const int mib = 1024 * 1024;
        const int headers = 16 * 1024;
        const double payloadFraction = 0.95;
        var bytesPerKbps = frames / (double)fps * 1000 / 8;
        var capacity = (limit * mib * payloadFraction - headers) / bytesPerKbps - audioKbps;
        var videoKbps = (int)Math.Clamp(Math.Floor(capacity), minVideoKbps, qualityKbps);
        double SizeMb(int rate) => ((rate + audioKbps) * bytesPerKbps + headers) / (payloadFraction * mib);
        return new VideoExportPlan
        {
            Error = capacity < minVideoKbps ? "video_size_limit_too_small" : null,
            Profile = vidcov ? "VIDCOV" : lowMemory ? "BALANCED_LOW_RAM" : mode.ToString(),
            Width = width,
            Height = height,
            Fps = fps,
            DurationSeconds = seconds,
            EstimatedSizeMb = SizeMb(videoKbps),
            MinimumSizeMb = SizeMb(minVideoKbps),
            TargetSizeMb = limit,
            VideoKbps = videoKbps,
            AudioKbps = audioKbps,
            Timeline = timeline,
            Mode = mode,
            LowMemory = lowMemory,
            ViewportWidth = viewportWidth,
            ViewportHeight = viewportHeight,
            LegacyCrop = crop
        };
    }

    private static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);
}
