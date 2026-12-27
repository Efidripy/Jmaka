using Jmaka.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Jmaka.Api.Tests;

public sealed class CanonicalImageContractTests
{
    private readonly ImagePipelineService _sut = new(NullLogger<ImagePipelineService>.Instance);

    [Fact]
    public void SplitViewRect_MapsZoomAndRejectsOversizedOrInvisiblePanels()
    {
        var view = new SplitViewRect(-50, 20, 400, 200, 318, 360);
        Assert.Equal(new Rectangle(-100, 40, 800, 400), view.MapToPanel(636, 720));
        Assert.Null((view with { ViewW = 0 }).MapToPanel(636, 720));
        Assert.Null((view with { W = double.MaxValue }).MapToPanel(636, 720));
        Assert.Null((view with { W = 8000, H = 8000 }).MapToPanel(636, 720));
        Assert.Null((view with { X = -401 }).MapToPanel(636, 720));
        Assert.Null((view with { H = -100 }).MapToPanel(636, 720));
    }

    [Fact]
    public async Task SaveCanonicalJpegAtomicAsync_ProducesCanonicalMetadataAndQuality()
    {
        using var temp = new TempDirectory();
        var outputPath = Path.Combine(temp.Path, "canonical.jpg");
        using var source = new Image<Rgba32>(12, 8, new Rgba32(20, 40, 60, 255));
        source.Metadata.ExifProfile = new ExifProfile();
        source.Metadata.ExifProfile.SetValue(ExifTag.ImageDescription, "must be stripped");

        await _sut.SaveCanonicalJpegAtomicAsync(source, outputPath, "test", CancellationToken.None);

        using var result = await Image.LoadAsync<Rgb24>(outputPath);
        Assert.Equal(JpegFormat.Instance, result.Metadata.DecodedImageFormat);
        Assert.Equal(ImagePipelineService.CanonicalJpegQuality, result.Metadata.GetJpegMetadata().Quality);
        Assert.NotNull(result.Metadata.IccProfile);
        Assert.NotEmpty(result.Metadata.IccProfile!.Entries);
        Assert.Null(result.Metadata.ExifProfile);
        Assert.Null(result.Metadata.IptcProfile);
        Assert.Null(result.Metadata.XmpProfile);
    }

    [Fact]
    public async Task SaveCanonicalJpegAtomicAsync_FlattensAlphaToWhite()
    {
        using var temp = new TempDirectory();
        var outputPath = Path.Combine(temp.Path, "alpha.jpg");
        using var source = new Image<Rgba32>(32, 32, new Rgba32(255, 0, 0, 0));

        await _sut.SaveCanonicalJpegAtomicAsync(source, outputPath, "alpha", CancellationToken.None);

        using var result = await Image.LoadAsync<Rgb24>(outputPath);
        var pixel = result[16, 16];
        Assert.InRange(pixel.R, (byte)245, byte.MaxValue);
        Assert.InRange(pixel.G, (byte)245, byte.MaxValue);
        Assert.InRange(pixel.B, (byte)245, byte.MaxValue);
    }

    [Fact]
    public async Task SaveCanonicalJpegAtomicAsync_AppliesExifOrientationBeforeStrippingExif()
    {
        using var temp = new TempDirectory();
        var outputPath = Path.Combine(temp.Path, "oriented.jpg");
        using var source = new Image<Rgba32>(3, 2, Color.Red);
        source.Metadata.ExifProfile = new ExifProfile();
        source.Metadata.ExifProfile.SetValue(ExifTag.Orientation, (ushort)6);

        await _sut.SaveCanonicalJpegAtomicAsync(source, outputPath, "oriented", CancellationToken.None);

        using var result = await Image.LoadAsync(outputPath);
        Assert.Equal(2, result.Width);
        Assert.Equal(3, result.Height);
        Assert.Null(result.Metadata.ExifProfile);
    }

    [Fact]
    public async Task ConvertToJpegSrgbAsync_ReportsDimensionsAfterAutoOrientation()
    {
        using var temp = new TempDirectory();
        var input = Path.Combine(temp.Path, "camera.upload");
        var output = Path.Combine(temp.Path, "normalized.jpg");
        using var source = new Image<Rgb24>(60, 40, Color.Red);
        source.Metadata.ExifProfile = new ExifProfile();
        source.Metadata.ExifProfile.SetValue(ExifTag.Orientation, (ushort)6);
        await source.SaveAsync(input, new JpegEncoder());

        var size = await _sut.ConvertToJpegSrgbAsync(input, output, CancellationToken.None);

        using var result = await Image.LoadAsync(output);
        Assert.Equal(new Size(40, 60), size);
        Assert.Equal(result.Size, size);
        Assert.Equal(92, result.Metadata.GetJpegMetadata().Quality);
        Assert.NotNull(result.Metadata.IccProfile);
        Assert.Null(result.Metadata.ExifProfile);
    }

    private static string Fixture(string file) => Path.Combine(AppContext.BaseDirectory, "Fixtures", file);

    [Theory]
    [InlineData("rgb.avif", 96, 64, "red")]
    [InlineData("odd.avif", 101, 73, "red")]
    [InlineData("rgb.heic", 96, 64, "red")]
    [InlineData("grid10.heic", 192, 128, "red")]
    [InlineData("premult.heic", 96, 64, "pink")]
    [InlineData("rotated.avif", 64, 96, "blue")]
    [InlineData("rotated.heic", 64, 96, "blue")]
    [InlineData("exif.heic", 64, 96, "blue")]
    [InlineData("alpha.avif", 96, 64, "white")]
    [InlineData("alpha.heic", 96, 64, "white")]
    public async Task HeifUpload_UsesContentAndProducesOrientedCanonicalJpeg(
        string file, int width, int height, string corner)
    {
        using var temp = new TempDirectory();
        var input = Path.Combine(temp.Path, "test.upload.image");
        var output = Path.Combine(temp.Path, "result.jpg");
        File.Copy(Fixture(file), input);

        var info = await _sut.IdentifyAndValidateAsync(input, ImageValidationLimits.Default, CancellationToken.None);
        // Only container transforms are visible before EXIF orientation is applied to the pixels.
        var raw = file == "exif.heic" ? new Size(96, 64) : new Size(width, height);
        Assert.Equal(new ImageIdentification(raw.Width, raw.Height, width * height, 1), info);
        var size = await _sut.ConvertToJpegSrgbAsync(input, output, CancellationToken.None);

        using var image = await Image.LoadAsync<Rgb24>(output);
        Assert.Equal(new Size(width, height), size);
        Assert.Equal(size, image.Size);
        Assert.Equal(JpegFormat.Instance, image.Metadata.DecodedImageFormat);
        Assert.Equal(92, image.Metadata.GetJpegMetadata().Quality);
        Assert.NotNull(image.Metadata.IccProfile);
        Assert.Null(image.Metadata.ExifProfile);
        Assert.Null(image.Metadata.XmpProfile);
        Assert.Null(image.Metadata.IptcProfile);
        var pixel = image[8, 8];
        Assert.True(corner switch
        {
            "red" => pixel is { R: > 200, G: < 60, B: < 60 },
            "blue" => pixel is { R: < 60, G: < 60, B: > 200 },
            "pink" => pixel is { R: > 245, G: >= 120 and <= 135, B: >= 120 and <= 135 },
            "white" => pixel is { R: > 245, G: > 245, B: > 245 },
            _ => false
        }, $"Expected {corner}, got {pixel}");
        if (corner == "red")
            Assert.True(image[width - 1, height - 1] is { R: > 200, G: > 200, B: < 60 }, "Last row should end in yellow.");
    }

    [Theory]
    [InlineData("multi.avif")]
    [InlineData("multi.heic")]
    public async Task HeifUpload_RejectsSequencesAndCollections(string file)
    {
        using var temp = new TempDirectory();
        var output = Path.Combine(temp.Path, "result.jpg");
        var input = Fixture(file);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => _sut.IdentifyAndValidateAsync(input, ImageValidationLimits.Default, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => _sut.ConvertToJpegSrgbAsync(input, output, CancellationToken.None));
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData("rgb.avif")]
    [InlineData("rgb.heic")]
    public async Task HeifUpload_EnforcesSizeLimitsAndRejectsTruncation(string file)
    {
        var input = Fixture(file);
        await Assert.ThrowsAsync<InvalidDataException>(() => _sut.IdentifyAndValidateAsync(
            input, ImageValidationLimits.Default with { MaxWidth = 95 }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => _sut.IdentifyAndValidateAsync(
            input, ImageValidationLimits.Default with { MaxPixels = 6143 }, CancellationToken.None));

        using var temp = new TempDirectory();
        var broken = Path.Combine(temp.Path, "short.upload");
        var output = Path.Combine(temp.Path, "result.jpg");
        var bytes = await File.ReadAllBytesAsync(input);
        foreach (var length in new[] { 16, 48, bytes.Length / 2 })
        {
            await File.WriteAllBytesAsync(broken, bytes[..length]);
            await Assert.ThrowsAsync<InvalidDataException>(
                () => _sut.ConvertToJpegSrgbAsync(broken, output, CancellationToken.None));
            Assert.False(File.Exists(output));
        }
    }

    [Fact]
    public async Task HeifUpload_ChecksCompatibleBrandsEvenWhenPrimaryBrandIsStillAvif()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "sequence.avif");
        var bytes = await File.ReadAllBytesAsync(Fixture("multi.avif"));
        "avif"u8.CopyTo(bytes.AsSpan(8, 4));
        await File.WriteAllBytesAsync(path, bytes);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => _sut.IdentifyAndValidateAsync(path, ImageValidationLimits.Default, CancellationToken.None));
        Assert.Contains("sequences", error.Message);
    }

    [Fact]
    public async Task UploadValidation_RejectsTiffRegardlessOfFileName()
    {
        using var temp = new TempDirectory();
        var input = Path.Combine(temp.Path, "photo.jpg");
        var output = Path.Combine(temp.Path, "normalized.jpg");
        using var source = new Image<Rgb24>(16, 8, Color.Green);
        await source.SaveAsync(input, new TiffEncoder());

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => _sut.IdentifyAndValidateAsync(input, ImageValidationLimits.Default, CancellationToken.None));
        Assert.Contains("TIFF", error.Message);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => _sut.ConvertToJpegSrgbAsync(input, output, CancellationToken.None));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task IdentifyAndValidateAsync_RejectsDimensionAndPixelLimitsBeforeDecode()
    {
        using var temp = new TempDirectory();
        var inputPath = Path.Combine(temp.Path, "large.png");
        using (var source = new Image<Rgba32>(20, 10, Color.Blue))
        {
            await source.SaveAsync(inputPath, new PngEncoder());
        }

        var dimensionLimits = new ImageValidationLimits(19, 10, 1_000, 1);
        var pixelLimits = new ImageValidationLimits(20, 10, 199, 1);

        var dimensionError = await Assert.ThrowsAsync<InvalidDataException>(
            () => _sut.IdentifyAndValidateAsync(inputPath, dimensionLimits, CancellationToken.None));
        var pixelError = await Assert.ThrowsAsync<InvalidDataException>(
            () => _sut.IdentifyAndValidateAsync(inputPath, pixelLimits, CancellationToken.None));

        Assert.Contains("dimensions", dimensionError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("pixel count", pixelError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IdentifyAndValidateAsync_RejectsAnimatedImageOverFrameLimit()
    {
        using var temp = new TempDirectory();
        var inputPath = Path.Combine(temp.Path, "animated.gif");
        using (var source = new Image<Rgba32>(4, 4, Color.Red))
        using (var secondFrame = new Image<Rgba32>(4, 4, Color.Blue))
        {
            source.Frames.AddFrame(secondFrame.Frames.RootFrame);
            await source.SaveAsync(inputPath, new GifEncoder());
        }

        var limits = new ImageValidationLimits(100, 100, 10_000, 1);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => _sut.IdentifyAndValidateAsync(inputPath, limits, CancellationToken.None));

        Assert.Contains("frame count", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaveNormalizedJpegAtomicAsync_RemovesGuidTempWhenPublishFails()
    {
        using var temp = new TempDirectory();
        var outputPath = Path.Combine(temp.Path, "destination.jpg");
        Directory.CreateDirectory(outputPath);
        using var source = new Image<Rgb24>(8, 8, Color.Green);
        using var normalized = _sut.NormalizeToSrgb(source.CloneAs<Rgb24>(), "atomic-cleanup");

        var error = await Record.ExceptionAsync(
            () => _sut.SaveNormalizedJpegAtomicAsync(normalized, outputPath, CancellationToken.None));

        Assert.NotNull(error);
        Assert.True(error is IOException or UnauthorizedAccessException, $"Unexpected exception: {error}");
        Assert.Empty(Directory.EnumerateFiles(temp.Path, "*.tmp.jpg"));
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"jmaka-image-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
