using System.Runtime.InteropServices;
using SkiaSharp;
using Backroom.Modules.Files.Application.Thumbnails;
using Backroom.Modules.Files.Application.Uploads;

namespace Backroom.Modules.Files.Infrastructure.Thumbnails;

/// <summary>
/// <see cref="IThumbnailGenerator"/> with SkiaSharp (MIT; docs/contracts/phase-2.md, "Server details (step 25, thumbnails)"). The bytes are untrusted:
/// <list type="bullet">
/// <item>The first bytes must be a PNG, JPEG, GIF or WebP signature (<see cref="FileSignatures"/>, the same sniffing as the upload) and the decoder must agree; nothing else (never SVG) is decoded.</item>
/// <item>The header's dimensions are read first and an image over <see cref="IThumbnailGenerator.MaxPixels"/> is refused before any pixel is decoded.</item>
/// <item>The codec decodes at the smallest scale it supports that is still at least as wide as the largest thumbnail (JPEG and WebP subsample while decoding, so a 50 megapixel photo never exists at full size), the first frame only (GIF, WebP and PNG animations show their first frame).</item>
/// <item>The EXIF orientation is applied to the small result, an image is never enlarged, and the output is a new lossy WebP: Skia's encoder writes pixels only, so no EXIF, GPS or colour profile of the source is carried over.</item>
/// </list>
/// </summary>
internal sealed class SkiaThumbnailGenerator : IThumbnailGenerator
{
    private const int Quality = 80;

    // Bytes the decoder, the resized copies and the encoder hold besides the pixels.
    private const long DecodeOverheadBytes = 8L * 1024 * 1024;

    private static readonly SKColorSpace s_srgb = SKColorSpace.CreateSrgb();

    // The thumbnails are always sRGB: a source in another colour space (Display P3, an ICC profile) is converted while it is decoded, so its colours are right and no profile is needed.
    private static SKImageInfo Info(int width, int height) => new(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, s_srgb);

    // The memory a decode needs is estimated from the header, worst case first: a format is given its cheap estimate only when the header proves the cheap decoder path
    // (a sequential JPEG whose first scan has every component, a plain lossy WebP, a PNG without interlacing). Anything the header does not prove, or does not show within the
    // bytes we have, costs the worst case, and an image whose worst case is over IThumbnailGenerator.MaxDecodeBytes is refused before it is decoded.
    private static long PngBytes(ReadOnlySpan<byte> data, long width, long height, long decoded)
    {
        // IHDR: width, height, bit depth (offset 24), colour type (25), compression, filter, interlace (28).
        if (data.Length < 29)
        {
            return decoded * 4;
        }

        var channels = data[25] switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 };
        var bytesPerChannel = data[24] >= 8 ? data[24] / 8 : 1;
        // The decoder keeps rows and a working copy (measured: 1.05 times the pixels). An interlaced image is decoded into a buffer of the whole image in the file's own format first.
        var bytes = decoded + (decoded / 2);
        return data[28] == 0 ? bytes : bytes + (width * height * channels * bytesPerChannel);
    }

    private static long JpegBytes(ReadOnlySpan<byte> data, long width, long height, long decoded)
    {
        var worst = (width * height * 4 * 2) + decoded;
        var position = 2;
        var components = 0;
        var sequential = false;
        while (position + 4 <= data.Length)
        {
            if (data[position] != 0xFF)
            {
                break;
            }

            var marker = data[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD8))
            {
                position += 2;
                continue;
            }

            var length = (data[position + 2] << 8) | data[position + 3];
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (position + 10 > data.Length)
                {
                    break;
                }

                // Only the sequential Huffman frames (baseline, extended) have the cheap path.
                sequential = marker is 0xC0 or 0xC1;
                components = data[position + 9];
            }
            else if (marker == 0xDA)
            {
                // The first scan: when it carries every component the decoder works in small strips; with one scan per component (or a progressive frame) it keeps the
                // coefficients of the whole image, two bytes a sample.
                if (components > 0 && position + 5 <= data.Length && sequential && data[position + 4] == components)
                {
                    return decoded;
                }

                return components > 0 ? (width * height * components * 2) + decoded : worst;
            }

            position += 2 + length;
        }

        return worst;
    }

    // "VP8 " right after the RIFF header is a plain lossy image. VP8X (alpha, animation, metadata) and VP8L (lossless) decode through full-size buffers: 8 bytes a pixel.
    private static long WebpBytes(ReadOnlySpan<byte> data, long width, long height, long decoded) =>
        data.Length >= 16 && data.Slice(12, 4).SequenceEqual("VP8 "u8) ? decoded : (width * height * 8) + decoded;

    public ThumbnailInspection Inspect(ReadOnlyMemory<byte> source, bool partial = false)
    {
        var family = FileSignatures.Detect(source.Span);
        if (family is not (ContentFamily.Png or ContentFamily.Jpeg or ContentFamily.Gif or ContentFamily.WebP))
        {
            return ThumbnailInspection.Failed(ThumbnailFailure.Unsupported);
        }

        using var stream = Stream(source);
        using var codec = SKCodec.Create(stream, out var result);
        if (codec is null || result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            return ThumbnailInspection.Failed(ThumbnailFailure.Corrupt);
        }

        // The decoder must agree with the signature that was sniffed.
        var expected = family switch
        {
            ContentFamily.Png => SKEncodedImageFormat.Png,
            ContentFamily.Jpeg => SKEncodedImageFormat.Jpeg,
            ContentFamily.Gif => SKEncodedImageFormat.Gif,
            _ => SKEncodedImageFormat.Webp,
        };
        if (codec.EncodedFormat != expected)
        {
            return ThumbnailInspection.Failed(ThumbnailFailure.Unsupported);
        }

        long width = codec.Info.Width;
        long height = codec.Info.Height;
        if (width <= 0 || height <= 0 || width * height > IThumbnailGenerator.MaxPixels)
        {
            return ThumbnailInspection.Failed(ThumbnailFailure.TooLarge, width, height);
        }

        // The largest thumbnail, as the viewer sees it, must not be taller than the cap (a 360 x 138800 image has no useful thumbnail and its encode would exceed what WebP can hold).
        // The orientation may be stored after the pixels (WebP keeps its EXIF at the end of the file): with only the start of the file (partial) both orientations are possible, the
        // image is refused only when both are too tall, and the estimate is the larger of the two.
        var orientations = partial ? new[] { false, true } : new[] { SwapsAxes(codec.EncodedOrigin) };
        var accepted = false;
        long decoded = 0;
        foreach (var swapped in orientations)
        {
            var orientedWidth = swapped ? height : width;
            var orientedHeight = swapped ? width : height;
            var outputWidth = Math.Min(ThumbnailSizes.All[^1], orientedWidth);
            if (Math.Round((double)orientedHeight * outputWidth / orientedWidth) > IThumbnailGenerator.MaxThumbnailHeight)
            {
                continue;
            }

            accepted = true;
            var scaled = DecodeSize(codec, ThumbnailSizes.All[^1], swapped);
            decoded = Math.Max(decoded, (long)scaled.Width * scaled.Height * 4);
        }

        if (!accepted)
        {
            return ThumbnailInspection.Failed(ThumbnailFailure.TooLarge, width, height);
        }

        var data = source.Span;
        var bytes = family switch
        {
            ContentFamily.Png => PngBytes(data, width, height, decoded),
            ContentFamily.Jpeg => JpegBytes(data, width, height, decoded),
            // GIF is decoded at full size whatever the thumbnail needs (measured: the frame, plus the output).
            ContentFamily.Gif => (width * height * 4) + decoded,
            _ => WebpBytes(data, width, height, decoded),
        };
        bytes += DecodeOverheadBytes;
        return bytes > IThumbnailGenerator.MaxDecodeBytes
            ? ThumbnailInspection.Failed(ThumbnailFailure.TooLarge, width, height)
            : new ThumbnailInspection(width, height, bytes, null);
    }

    public ThumbnailResult Generate(ReadOnlyMemory<byte> source)
    {
        var inspection = Inspect(source);
        if (inspection.Failure is { } failure)
        {
            return ThumbnailResult.Failed(failure, inspection.Width * inspection.Height);
        }

        var pixels = inspection.Width * inspection.Height;
        using var stream = Stream(source);
        using var codec = SKCodec.Create(stream, out _);
        if (codec is null)
        {
            return ThumbnailResult.Failed(ThumbnailFailure.Corrupt, pixels);
        }

        var origin = codec.EncodedOrigin;
        var scaled = DecodeSize(codec, ThumbnailSizes.All[^1], SwapsAxes(origin));
        using var decoded = new SKBitmap(Info(scaled.Width, scaled.Height));
        // The first frame only. Anything but a complete decode (damaged or cut-off data) is a failure, never a half image.
        if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success)
        {
            return ThumbnailResult.Failed(ThumbnailFailure.Corrupt, pixels);
        }

        var swapped = SwapsAxes(origin);
        var thumbnails = new List<GeneratedThumbnail>(ThumbnailSizes.All.Count);
        // Largest first: the next one is made from the one before it, which is small.
        SKBitmap? previous = null;
        try
        {
            foreach (var width in ThumbnailSizes.All.OrderByDescending(size => size))
            {
                var from = previous ?? decoded;
                // Sizes as the viewer sees them (after the orientation); never larger than the source.
                var orientedWidth = swapped ? from.Height : from.Width;
                var orientedHeight = swapped ? from.Width : from.Height;
                var targetWidth = Math.Min(width, orientedWidth);
                var targetHeight = (int)Math.Max(1, Math.Round((double)orientedHeight * targetWidth / orientedWidth));
                // The same size in the stored orientation.
                var storedWidth = swapped ? targetHeight : targetWidth;
                var storedHeight = swapped ? targetWidth : targetHeight;
                var resized = storedWidth == from.Width && storedHeight == from.Height
                    ? from.Copy()
                    : from.Resize(Info(storedWidth, storedHeight), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized is null)
                {
                    return ThumbnailResult.Failed(ThumbnailFailure.Corrupt, pixels);
                }

                previous?.Dispose();
                previous = resized;
                using var upright = Orient(resized, origin, targetWidth, targetHeight);
                // The pixels are sRGB; they are encoded without a colour space attached, so the encoder writes no profile (WebP without one means sRGB).
                using var pixmap = new SKPixmap(new SKImageInfo(upright.Width, upright.Height, SKColorType.Rgba8888, SKAlphaType.Premul), upright.GetPixels(), upright.RowBytes);
                using var encoded = pixmap.Encode(SKEncodedImageFormat.Webp, Quality);
                if (encoded is null)
                {
                    return ThumbnailResult.Failed(ThumbnailFailure.Corrupt, pixels);
                }

                thumbnails.Add(new GeneratedThumbnail(width, upright.Width, upright.Height, encoded.ToArray()));
            }
        }
        finally
        {
            previous?.Dispose();
        }

        thumbnails.Sort((left, right) => left.WidthKey.CompareTo(right.WidthKey));
        return ThumbnailResult.Success(thumbnails, pixels);
    }

    // The smallest size the codec can decode to that is at least as wide as the target (JPEG: eighths, WebP: any), or the full size. A codec may round its
    // scale down, so the scale is raised until the result is wide enough; a thumbnail is never made from fewer pixels than it shows.
    private static SKSizeI DecodeSize(SKCodec codec, int targetWidth, bool swapped)
    {
        var info = codec.Info;
        var longSide = swapped ? info.Height : info.Width;
        var full = new SKSizeI(info.Width, info.Height);
        if (longSide <= targetWidth)
        {
            return full;
        }

        for (var scale = (float)targetWidth / longSide; scale < 1f; scale += 0.125f)
        {
            var scaled = codec.GetScaledDimensions(scale);
            if (scaled.Width <= 0 || scaled.Height <= 0 || scaled.Width > info.Width || scaled.Height > info.Height)
            {
                continue;
            }

            if ((swapped ? scaled.Height : scaled.Width) >= targetWidth)
            {
                return scaled;
            }
        }

        return full;
    }

    private static bool SwapsAxes(SKEncodedOrigin origin) =>
        origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    // Draws the stored bitmap upright into a bitmap of the oriented size (width x height).
    private static SKBitmap Orient(SKBitmap stored, SKEncodedOrigin origin, int width, int height)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
        {
            return stored.Copy();
        }

        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => Matrix(-1, 0, width, 0, 1, 0),
            SKEncodedOrigin.BottomRight => Matrix(-1, 0, width, 0, -1, height),
            SKEncodedOrigin.BottomLeft => Matrix(1, 0, 0, 0, -1, height),
            SKEncodedOrigin.LeftTop => Matrix(0, 1, 0, 1, 0, 0),
            SKEncodedOrigin.RightTop => Matrix(0, -1, width, 1, 0, 0),
            SKEncodedOrigin.RightBottom => Matrix(0, -1, width, -1, 0, height),
            SKEncodedOrigin.LeftBottom => Matrix(0, 1, 0, -1, 0, height),
            _ => SKMatrix.Identity,
        };
        var upright = new SKBitmap(Info(width, height));
        using var canvas = new SKCanvas(upright);
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(matrix);
        canvas.DrawBitmap(stored, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), null);
        return upright;
    }

    private static SKMatrix Matrix(float scaleX, float skewX, float transX, float skewY, float scaleY, float transY) =>
        new() { ScaleX = scaleX, SkewX = skewX, TransX = transX, SkewY = skewY, ScaleY = scaleY, TransY = transY, Persp2 = 1 };

    private static MemoryStream Stream(ReadOnlyMemory<byte> source) =>
        MemoryMarshal.TryGetArray(source, out var segment) && segment.Array is { } array
            ? new MemoryStream(array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(source.ToArray(), writable: false);
}
