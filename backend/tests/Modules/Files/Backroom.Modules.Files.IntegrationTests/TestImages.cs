using System.IO.Compression;
using SkiaSharp;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>Real images made on the fly: coloured quadrants (so an orientation is visible), an EXIF orientation, a decompression bomb and large photos.</summary>
internal static class TestImages
{
    public static readonly SKColor Red = new(255, 0, 0);
    public static readonly SKColor Green = new(0, 255, 0);
    public static readonly SKColor Blue = new(0, 0, 255);
    public static readonly SKColor Yellow = new(255, 255, 0);

    /// <summary>Red top left, green top right, blue bottom left, yellow bottom right.</summary>
    public static byte[] Quadrants(int width, int height, SKEncodedImageFormat format, int exifOrientation = 0)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint();
            Fill(canvas, paint, Red, 0, 0, width / 2, height / 2);
            Fill(canvas, paint, Green, width / 2, 0, width, height / 2);
            Fill(canvas, paint, Blue, 0, height / 2, width / 2, height);
            Fill(canvas, paint, Yellow, width / 2, height / 2, width, height);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 95);
        var bytes = data.ToArray();
        return exifOrientation > 0 && format == SKEncodedImageFormat.Jpeg ? WithExifOrientation(bytes, exifOrientation) : bytes;
    }

    /// <summary>A PNG with a transparent left half.</summary>
    public static byte[] HalfTransparentPng(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = Red };
            canvas.DrawRect(width / 2, 0, width - (width / 2), height, paint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>A photo-like image of the given size (smooth colour, per-pixel detail), so compressed sizes are realistic.</summary>
    public static byte[] Photo(int width, int height, SKEncodedImageFormat format, int quality = 85)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var pixels = bitmap.GetPixelSpan();
        var row = new byte[width * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var detail = (((x * 73856093) ^ (y * 19349663)) & 31) - 16;
                row[x * 4] = (byte)Math.Clamp((x * 255 / width) + detail, 0, 255);
                row[(x * 4) + 1] = (byte)Math.Clamp((y * 255 / height) + detail, 0, 255);
                row[(x * 4) + 2] = (byte)Math.Clamp((((x / 16) + (y / 16)) % 2 * 120) + 40 + detail, 0, 255);
                row[(x * 4) + 3] = 255;
            }

            row.CopyTo(pixels[(y * width * 4)..]);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    /// <summary>A valid 1-bit PNG of <paramref name="width"/> by <paramref name="height"/> pixels that is tiny (all zeros): a decompression bomb when it declares more than 50 megapixels.</summary>
    public static byte[] BombPng(int width, int height)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteBigEndian(header, 0, (uint)width);
        WriteBigEndian(header, 4, (uint)height);
        header[8] = 1; // bit depth
        header[9] = 0; // grayscale
        WriteChunk(output, "IHDR"u8, header);
        using var raw = new MemoryStream();
        using (var zlib = new ZLibStream(raw, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var line = new byte[1 + ((width + 7) / 8)];
            for (var y = 0; y < height; y++)
            {
                zlib.Write(line);
            }
        }

        WriteChunk(output, "IDAT"u8, raw.ToArray());
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    /// <summary>Text hidden in a comment segment of the JPEGs with an orientation: metadata that must not survive a thumbnail.</summary>
    public const string MetadataMarker = "BACKROOM-METADATA-MARKER";

    /// <summary>The JPEG with an EXIF segment that carries the orientation (1 to 8) and a comment segment with <see cref="MetadataMarker"/>.</summary>
    public static byte[] WithExifOrientation(byte[] jpeg, int orientation)
    {
        byte[] tiff =
        [
            (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8,
            0, 1, // one entry
            0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, // Orientation, SHORT, 1 value
            0, 0, 0, 0, // no next IFD
        ];
        var length = 2 + 6 + tiff.Length;
        using var output = new MemoryStream();
        output.Write(jpeg.AsSpan(0, 2)); // SOI
        output.Write([0xFF, 0xE1, (byte)(length >> 8), (byte)length]);
        output.Write("Exif\0\0"u8);
        output.Write(tiff);
        var comment = System.Text.Encoding.ASCII.GetBytes(MetadataMarker);
        output.Write([0xFF, 0xFE, 0, (byte)(comment.Length + 2)]);
        output.Write(comment);
        output.Write(jpeg.AsSpan(2));
        return output.ToArray();
    }

    /// <summary>The colour at the centre of one quadrant (0 top left, 1 top right, 2 bottom left, 3 bottom right) of a decoded image.</summary>
    public static SKColor QuadrantColor(SKBitmap bitmap, int quadrant)
    {
        var x = (quadrant % 2 == 0 ? 1 : 3) * bitmap.Width / 4;
        var y = (quadrant / 2 == 0 ? 1 : 3) * bitmap.Height / 4;
        return bitmap.GetPixel(x, y);
    }

    public static bool IsNear(SKColor actual, SKColor expected) =>
        Math.Abs(actual.Red - expected.Red) < 40 && Math.Abs(actual.Green - expected.Green) < 40 && Math.Abs(actual.Blue - expected.Blue) < 40;

    private static void Fill(SKCanvas canvas, SKPaint paint, SKColor color, int left, int top, int right, int bottom)
    {
        paint.Color = color;
        canvas.DrawRect(left, top, right - left, bottom - top, paint);
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, byte[] data)
    {
        Span<byte> number = stackalloc byte[4];
        WriteBigEndian(number, 0, (uint)data.Length);
        output.Write(number);
        output.Write(type);
        output.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var value in type)
        {
            crc = Crc(crc, value);
        }

        foreach (var value in data)
        {
            crc = Crc(crc, value);
        }

        WriteBigEndian(number, 0, ~crc);
        output.Write(number);
    }

    private static uint Crc(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return crc;
    }

    private static void WriteBigEndian(Span<byte> target, int offset, uint value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }
}
