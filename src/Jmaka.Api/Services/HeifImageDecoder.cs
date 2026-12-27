using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using LibHeifSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Jmaka.Api.Services;

internal static class HeifImageDecoder
{
    static HeifImageDecoder()
    {
        // Prefer only the packaged codec. An unrelated library on PATH may lack AV1 or HEVC.
        var library = new Lazy<IntPtr>(() =>
        {
            var file = OperatingSystem.IsWindows() ? "heif.dll" : "libheif.so";
            var published = Path.Combine(AppContext.BaseDirectory, file);
            return NativeLibrary.Load(File.Exists(published) ? published :
                Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", file));
        });
        NativeLibrary.SetDllImportResolver(typeof(HeifContext).Assembly,
            (name, _, _) => name == "libheif" ? library.Value : IntPtr.Zero);
    }

    public static bool IsExtension(string extension) => extension is ".avif" or ".heic" or ".heif" or ".hif";

    public static bool IsUnavailable(Exception error) =>
        error.GetBaseException() is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    public static string? Detect(Stream input)
    {
        Span<byte> header = stackalloc byte[16];
        var read = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        input.Position = 0;
        if (read < header.Length || !header[4..8].SequenceEqual("ftyp"u8)) return null;

        // AVIF sequences may expose just one top-level item. Inspect the file type box before decoding.
        var size = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (size is < 16 or > 4096 || size % 4 != 0 || size > input.Length)
            throw new InvalidDataException("Invalid image file type box.");

        var brands = new byte[size];
        input.ReadExactly(brands);
        input.Position = 0;
        string? format = null;
        for (var i = 8; i < brands.Length; i += 4)
        {
            if (i == 12) continue; // minor version
            var brand = Encoding.ASCII.GetString(brands, i, 4);
            switch (brand)
            {
                case "avis" or "msf1" or "hevc" or "hevx" or "hevm" or "hevs":
                    throw new InvalidDataException("Image sequences are not supported.");
                case "avif":
                    format = ".avif";
                    break;
                case "heic" or "heix" or "heim" or "heis":
                    format = ".heic";
                    break;
                case "mif1":
                    format ??= ".heif";
                    break;
            }
        }
        return format;
    }

    public static (ImageIdentification Info, Image? Pixels) Read(
        Stream input, ImageValidationLimits limits, bool decode, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var context = new HeifContext(input, leaveOpen: true);
            context.SetMaximumImageSizeLimit(Math.Max(limits.MaxWidth, limits.MaxHeight));
            context.SetMaximumDecodingThreads(2);
            using var handle = context.GetPrimaryImageHandle();
            var info = limits.Check(handle.Width, handle.Height, context.GetTopLevelImageIds().Count);
            if (!decode) return (info, null);

            ct.ThrowIfCancellationRequested();
            using var decoded = handle.Decode(HeifColorspace.Rgb, HeifChroma.InterleavedRgba32,
                new HeifDecodingOptions { ConvertHdrToEightBit = true, Strict = true });
            var plane = decoded.GetPlane(HeifChannel.Interleaved);
            var rowBytes = checked(info.Width * 4);
            if (plane.Width != info.Width || plane.Height != info.Height || plane.Scan0 == IntPtr.Zero ||
                plane.Stride < rowBytes || (long)plane.Stride * plane.Height > int.MaxValue)
                throw new InvalidDataException("Unexpected HEIF pixel layout.");

            var image = new Image<Rgba32>(info.Width, info.Height);
            try
            {
                var row = new byte[rowBytes];
                var premultiplied = decoded.IsPremultipliedAlpha;
                image.ProcessPixelRows(rows =>
                {
                    for (var y = 0; y < rows.Height; y++)
                    {
                        ct.ThrowIfCancellationRequested();
                        Marshal.Copy(plane.Scan0 + y * plane.Stride, row, 0, rowBytes);
                        var pixels = rows.GetRowSpan(y);
                        MemoryMarshal.Cast<byte, Rgba32>(row).CopyTo(pixels);
                        if (!premultiplied) continue;

                        // Rgba32 stores straight alpha. Leaving premultiplied RGB darkens translucent edges twice.
                        foreach (ref var pixel in pixels)
                        {
                            if (pixel.A is 0 or 255) continue;
                            pixel.R = Unpremultiply(pixel.R, pixel.A);
                            pixel.G = Unpremultiply(pixel.G, pixel.A);
                            pixel.B = Unpremultiply(pixel.B, pixel.A);
                        }
                    }
                });

                // libheif already applies container rotation and mirror properties.
                if (!context.GetTransformationProperties(handle).Any(p => p is RotationTransformationProperty or MirrorTransformationProperty)
                    && handle.GetExifMetadata() is { Length: > 0 } exif)
                {
                    image.Metadata.ExifProfile = new ExifProfile(exif);
                    image.Mutate(op => op.AutoOrient());
                    image.Metadata.ExifProfile = null;
                }
                return (info, image);
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }
        catch (HeifException ex)
        {
            throw new InvalidDataException("Invalid or unsupported HEIF image.", ex);
        }
    }

    private static byte Unpremultiply(byte channel, byte alpha) =>
        (byte)Math.Min(255, (channel * 255 + alpha / 2) / alpha);
}
