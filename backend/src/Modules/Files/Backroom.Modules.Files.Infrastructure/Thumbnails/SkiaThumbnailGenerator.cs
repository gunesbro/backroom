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

    public ThumbnailInspection Inspect(ReadOnlyMemory<byte> source)
    {
        if (!IsRaster(source.Span))
        {
            return ThumbnailInspection.Failed(ThumbnailFailure.Unsupported);
        }

        using var stream = Stream(source);
        using var codec = SKCodec.Create(stream, out var result);
        if (codec is null || result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            return ThumbnailInspection.Failed(ThumbnailFailure.Corrupt);
        }

        if (codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp))
        {
            return ThumbnailInspection.Failed(ThumbnailFailure.Unsupported);
        }

        long width = codec.Info.Width;
        long height = codec.Info.Height;
        if (width <= 0 || height <= 0 || width * height > IThumbnailGenerator.MaxPixels)
        {
            return ThumbnailInspection.Failed(ThumbnailFailure.TooLarge, width, height);
        }

        var scaled = DecodeSize(codec, ThumbnailSizes.All[^1]);
        // The decoded bitmap plus the resized copies (small).
        return new ThumbnailInspection(width, height, (long)scaled.Width * scaled.Height * 4 + (1L << 20), null);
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
        var scaled = DecodeSize(codec, ThumbnailSizes.All[^1]);
        using var decoded = new SKBitmap(new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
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
                    : from.Resize(new SKImageInfo(storedWidth, storedHeight, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized is null)
                {
                    return ThumbnailResult.Failed(ThumbnailFailure.Corrupt, pixels);
                }

                previous?.Dispose();
                previous = resized;
                using var upright = Orient(resized, origin, targetWidth, targetHeight);
                using var image = SKImage.FromBitmap(upright);
                using var encoded = image.Encode(SKEncodedImageFormat.Webp, Quality);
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

    private static bool IsRaster(ReadOnlySpan<byte> head) =>
        FileSignatures.Detect(head) is ContentFamily.Png or ContentFamily.Jpeg or ContentFamily.Gif or ContentFamily.WebP;

    // The smallest size the codec can decode to that is at least as wide as the target (JPEG: eighths, WebP: any), or the full size. A codec may round its
    // scale down, so the scale is raised until the result is wide enough; a thumbnail is never made from fewer pixels than it shows.
    private static SKSizeI DecodeSize(SKCodec codec, int targetWidth)
    {
        var info = codec.Info;
        var swapped = SwapsAxes(codec.EncodedOrigin);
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
        var upright = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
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
