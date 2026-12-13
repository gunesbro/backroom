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

    /// <summary>
    /// A GIF whose frames are filled with one colour each (red, green, blue, yellow by index 0 to 3). Written by hand (Skia cannot encode GIF), with a real LZW stream, so a decoder
    /// sees <paramref name="frames"/> frames of <paramref name="width"/> x <paramref name="height"/> pixels.
    /// </summary>
    public static byte[] Gif(int width, int height, params int[] frames)
    {
        using var output = new MemoryStream();
        output.Write("GIF89a"u8);
        WriteLittleEndian(output, width);
        WriteLittleEndian(output, height);
        output.WriteByte(0xF1); // a global colour table of 4 entries
        output.WriteByte(0);
        output.WriteByte(0);
        foreach (var color in new[] { Red, Green, Blue, Yellow })
        {
            output.WriteByte(color.Red);
            output.WriteByte(color.Green);
            output.WriteByte(color.Blue);
        }

        foreach (var index in frames)
        {
            output.WriteByte(0x2C);
            WriteLittleEndian(output, 0);
            WriteLittleEndian(output, 0);
            WriteLittleEndian(output, width);
            WriteLittleEndian(output, height);
            output.WriteByte(0);
            output.WriteByte(2); // the smallest code size
            var data = LzwOfOneColor((long)width * height, index);
            for (var offset = 0; offset < data.Length; offset += 255)
            {
                var length = Math.Min(255, data.Length - offset);
                output.WriteByte((byte)length);
                output.Write(data, offset, length);
            }

            output.WriteByte(0);
        }

        output.WriteByte(0x3B);
        return output.ToArray();
    }

    /// <summary>
    /// A PNG of zeros with the given bit depth, colour type and (Adam7) interlacing, as large as asked for in a few kilobytes: what a decoder must hold to read it depends on the format, not on the file's size.
    /// </summary>
    public static byte[] ZeroPng(int width, int height, int bitDepth, int colorType, bool interlaced)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteBigEndian(header, 0, (uint)width);
        WriteBigEndian(header, 4, (uint)height);
        header[8] = (byte)bitDepth;
        header[9] = (byte)colorType;
        header[12] = (byte)(interlaced ? 1 : 0);
        WriteChunk(output, "IHDR"u8, header);
        var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 };
        var bitsPerPixel = channels * bitDepth;
        using var raw = new MemoryStream();
        using (var zlib = new ZLibStream(raw, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            int[][] passes = interlaced
                ? [[0, 0, 8, 8], [4, 0, 8, 8], [0, 4, 4, 8], [2, 0, 4, 4], [0, 2, 2, 4], [1, 0, 2, 2], [0, 1, 1, 2]]
                : [[0, 0, 1, 1]];
            foreach (var pass in passes)
            {
                var passWidth = width > pass[0] ? (width - pass[0] + pass[2] - 1) / pass[2] : 0;
                var passHeight = height > pass[1] ? (height - pass[1] + pass[3] - 1) / pass[3] : 0;
                if (passWidth == 0 || passHeight == 0)
                {
                    continue;
                }

                var line = new byte[1 + (((passWidth * bitsPerPixel) + 7) / 8)];
                for (var y = 0; y < passHeight; y++)
                {
                    zlib.Write(line);
                }
            }
        }

        WriteChunk(output, "IDAT"u8, raw.ToArray());
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    /// <summary>The JPEG with its first scan carrying one component only (the other two follow in scans of their own): the decoder has to keep the coefficients of the whole image.</summary>
    public static byte[] AsSingleComponentScan(byte[] baselineJpeg)
    {
        for (var index = 2; index + 5 < baselineJpeg.Length; index++)
        {
            if (baselineJpeg[index] == 0xFF && baselineJpeg[index + 1] == 0xDA)
            {
                var length = (baselineJpeg[index + 2] << 8) | baselineJpeg[index + 3];
                var end = index + 2 + length;
                using var output = new MemoryStream();
                output.Write(baselineJpeg, 0, index);
                output.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, baselineJpeg[index + 5], baselineJpeg[index + 6], baselineJpeg[end - 3], baselineJpeg[end - 2], baselineJpeg[end - 1]]);
                output.Write(baselineJpeg, end, baselineJpeg.Length - end);
                return output.ToArray();
            }
        }

        throw new InvalidOperationException("No scan header.");
    }

    /// <summary>A WebP with the extended header and an EXIF chunk after the image data (where WebP keeps it) that carries the orientation.</summary>
    public static byte[] WebpWithExifOrientation(byte[] plainWebp, int width, int height, int orientation)
    {
        using var output = new MemoryStream();
        var chunks = plainWebp.AsSpan(12); // the "VP8 " chunk of the simple file format
        var exif = new byte[]
        {
            0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, // little-endian TIFF header, first IFD at 8
            0x01, 0x00, // one entry
            0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, (byte)orientation, 0x00, 0x00, 0x00, // Orientation, SHORT, one value
            0x00, 0x00, 0x00, 0x00, // no next IFD
        };
        var vp8x = new byte[10];
        vp8x[0] = 0x08; // the EXIF flag
        vp8x[4] = (byte)((width - 1) & 0xFF);
        vp8x[5] = (byte)(((width - 1) >> 8) & 0xFF);
        vp8x[6] = (byte)(((width - 1) >> 16) & 0xFF);
        vp8x[7] = (byte)((height - 1) & 0xFF);
        vp8x[8] = (byte)(((height - 1) >> 8) & 0xFF);
        vp8x[9] = (byte)(((height - 1) >> 16) & 0xFF);
        var payload = 4 + 8 + vp8x.Length + chunks.Length + 8 + exif.Length;
        output.Write("RIFF"u8);
        output.Write(BitConverter.GetBytes(payload));
        output.Write("WEBP"u8);
        output.Write("VP8X"u8);
        output.Write(BitConverter.GetBytes(vp8x.Length));
        output.Write(vp8x);
        output.Write(chunks);
        output.Write("EXIF"u8);
        output.Write(BitConverter.GetBytes(exif.Length));
        output.Write(exif);
        return output.ToArray();
    }

    /// <summary>A lossy WebP with an alpha channel (VP8X and ALPH chunks).</summary>
    public static byte[] LossyWebpWithAlpha(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, height), [new SKColor(200, 30, 30, 255), new SKColor(30, 30, 200, 40)], SKShaderTileMode.Clamp) };
            canvas.DrawRect(0, 0, width, height, paint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Webp, 80);
        return data.ToArray();
    }

    /// <summary>A JPEG whose frame header says "progressive" (SOF2) instead of "baseline": a decoder allocates what a progressive image needs before it reads a scan (which then fails).</summary>
    public static byte[] AsProgressiveHeader(byte[] baselineJpeg)
    {
        var copy = (byte[])baselineJpeg.Clone();
        for (var index = 2; index + 1 < copy.Length; index++)
        {
            if (copy[index] == 0xFF && copy[index + 1] == 0xC0)
            {
                copy[index + 1] = 0xC2;
                // A progressive scan has to say which part of the coefficients it carries: the first scan is the DC part (spectral selection 0 to 0).
                for (var scan = index; scan + 1 < copy.Length; scan++)
                {
                    if (copy[scan] == 0xFF && copy[scan + 1] == 0xDA)
                    {
                        var components = copy[scan + 4];
                        copy[scan + 5 + (components * 2) + 1] = 0;
                        break;
                    }
                }

                return copy;
            }
        }

        throw new InvalidOperationException("No baseline frame header.");
    }

    /// <summary>A JPEG in the Display P3 colour space (the encoder embeds the profile): every pixel has the colour (red, green, blue) as P3 values.</summary>
    public static byte[] DisplayP3Jpeg(int width, int height, byte red, byte green, byte blue)
    {
        var p3 = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, p3));
        FillRaw(bitmap, red, green, blue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        return data.ToArray();
    }

    /// <summary>What the colour (red, green, blue) in Display P3 looks like in sRGB, as Skia converts it.</summary>
    public static SKColor DisplayP3InSrgb(byte red, byte green, byte blue)
    {
        var p3 = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        using var source = new SKBitmap(new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Premul, p3));
        FillRaw(source, red, green, blue);
        using var target = new SKBitmap(new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()));
        using (var canvas = new SKCanvas(target))
        {
            canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), null);
        }

        return target.GetPixel(0, 0);
    }

    // The values are written as they are, in the bitmap's own colour space (Erase would convert an sRGB colour into it).
    private static void FillRaw(SKBitmap bitmap, byte red, byte green, byte blue)
    {
        var pixels = bitmap.GetPixelSpan();
        for (var offset = 0; offset + 3 < pixels.Length; offset += 4)
        {
            pixels[offset] = red;
            pixels[offset + 1] = green;
            pixels[offset + 2] = blue;
            pixels[offset + 3] = 255;
        }
    }

    // The LZW stream (minimum code size 2) of count pixels of one colour.
    private static byte[] LzwOfOneColor(long count, int color)
    {
        const int Clear = 4;
        const int EndOfInformation = 5;
        var codes = new Dictionary<int, int>();
        using var output = new MemoryStream();
        var bits = 0;
        var bitCount = 0;
        var size = 3;
        var next = EndOfInformation + 1;

        void Emit(int code)
        {
            bits |= code << bitCount;
            bitCount += size;
            while (bitCount >= 8)
            {
                output.WriteByte((byte)(bits & 0xFF));
                bits >>= 8;
                bitCount -= 8;
            }
        }

        Emit(Clear);
        var prefix = color;
        for (long index = 1; index < count; index++)
        {
            var key = (prefix << 8) | color;
            if (codes.TryGetValue(key, out var existing))
            {
                prefix = existing;
                continue;
            }

            Emit(prefix);
            if (next < 4096)
            {
                codes[key] = next;
                if (next == (1 << size) && size < 12)
                {
                    size++;
                }

                next++;
            }
            else
            {
                Emit(Clear);
                codes.Clear();
                size = 3;
                next = EndOfInformation + 1;
            }

            prefix = color;
        }

        Emit(prefix);
        Emit(EndOfInformation);
        if (bitCount > 0)
        {
            output.WriteByte((byte)(bits & 0xFF));
        }

        return output.ToArray();
    }

    private static void WriteLittleEndian(Stream output, int value)
    {
        output.WriteByte((byte)(value & 0xFF));
        output.WriteByte((byte)(value >> 8));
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
