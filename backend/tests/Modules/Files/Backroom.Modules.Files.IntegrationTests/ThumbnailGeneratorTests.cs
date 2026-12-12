using System.Text;
using AwesomeAssertions;
using SkiaSharp;
using Backroom.Modules.Files.Application.Thumbnails;
using Backroom.Modules.Files.Infrastructure.Thumbnails;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>
/// The decoder behind thumbnails (docs/contracts/phase-2.md, flow 6, step 3 and "Server details (step 25, thumbnails)"): untrusted input, header limits, orientation, no metadata, never larger than the source.
/// No database or storage: real images made in memory.
/// </summary>
[Trait("Category", "Privacy")]
public sealed class ThumbnailGeneratorTests
{
    private readonly SkiaThumbnailGenerator _generator = new();

    [Fact]
    public void Generate_ForAPng_MakesTwoWebpThumbnailsOfTheRequestedWidthsAsync()
    {
        var source = TestImages.Quadrants(800, 600, SKEncodedImageFormat.Png);

        var result = _generator.Generate(source);

        result.Failure.Should().BeNull();
        result.Thumbnails!.Select(thumbnail => (thumbnail.WidthKey, thumbnail.Width, thumbnail.Height)).Should().Equal((64, 64, 48), (360, 360, 270));
        foreach (var thumbnail in result.Thumbnails!)
        {
            Encoding.ASCII.GetString(thumbnail.Content, 0, 4).Should().Be("RIFF");
            Encoding.ASCII.GetString(thumbnail.Content, 8, 4).Should().Be("WEBP");
            using var decoded = SKBitmap.Decode(thumbnail.Content);
            (decoded.Width, decoded.Height).Should().Be((thumbnail.Width, thumbnail.Height));
        }
    }

    [Fact]
    public void Generate_ForASmallImage_NeverEnlargesIt()
    {
        var result = _generator.Generate(TestImages.Quadrants(40, 30, SKEncodedImageFormat.Png));

        result.Thumbnails!.Should().OnlyContain(thumbnail => thumbnail.Width == 40 && thumbnail.Height == 30);
    }

    [Theory]
    [InlineData(1, "RGBY")]
    [InlineData(2, "GRYB")]
    [InlineData(3, "YBGR")]
    [InlineData(4, "BYRG")]
    [InlineData(5, "RBGY")]
    [InlineData(6, "BRYG")]
    [InlineData(7, "YGBR")]
    [InlineData(8, "GYRB")]
    public void Generate_AppliesTheExifOrientation(int orientation, string expectedQuadrants)
    {
        // Quadrants in reading order (top left, top right, bottom left, bottom right) as the viewer must see them: R(ed) G(reen) B(lue) Y(ellow).
        var source = TestImages.Quadrants(400, 200, SKEncodedImageFormat.Jpeg, orientation);

        var result = _generator.Generate(source);

        var thumbnail = result.Thumbnails!.Single(item => item.WidthKey == 360);
        var swapped = orientation >= 5;
        (thumbnail.Width, thumbnail.Height).Should().Be(swapped ? (200, 400) : (360, 180), "the sizes are those the viewer sees; a side is never enlarged");
        using var decoded = SKBitmap.Decode(thumbnail.Content);
        for (var quadrant = 0; quadrant < 4; quadrant++)
        {
            var expected = expectedQuadrants[quadrant] switch { 'R' => TestImages.Red, 'G' => TestImages.Green, 'B' => TestImages.Blue, _ => TestImages.Yellow };
            TestImages.IsNear(TestImages.QuadrantColor(decoded, quadrant), expected).Should().BeTrue($"quadrant {quadrant} of orientation {orientation}");
        }
    }

    [Fact]
    public void Generate_DropsTheMetadataOfTheSource()
    {
        var source = TestImages.Quadrants(200, 100, SKEncodedImageFormat.Jpeg, 6);
        Encoding.ASCII.GetString(source).Should().Contain(TestImages.MetadataMarker, "the source carries it");

        var result = _generator.Generate(source);

        foreach (var thumbnail in result.Thumbnails!)
        {
            var text = Encoding.Latin1.GetString(thumbnail.Content);
            text.Should().NotContain(TestImages.MetadataMarker).And.NotContain("EXIF").And.NotContain("Exif").And.NotContain("XMP");
            using var codec = SKCodec.Create(new MemoryStream(thumbnail.Content));
            codec.EncodedOrigin.Should().Be(SKEncodedOrigin.TopLeft, "the orientation was applied to the pixels");
        }
    }

    [Fact]
    public void Generate_DropsTheColourProfileOfTheSourceAndConvertsToSrgb()
    {
        var source = TestImages.DisplayP3Jpeg(400, 300, 30, 220, 60);
        Encoding.Latin1.GetString(source).Should().Contain("ICC_PROFILE", "the source carries a colour profile");
        using (var codec = SKCodec.Create(new MemoryStream(source)))
        {
            codec.Info.ColorSpace.Should().NotBeNull();
        }

        var result = _generator.Generate(source);

        var expected = TestImages.DisplayP3InSrgb(30, 220, 60);
        foreach (var thumbnail in result.Thumbnails!)
        {
            Encoding.Latin1.GetString(thumbnail.Content).Should().NotContain("ICCP", "no colour profile is carried over");
            using var decoded = SKBitmap.Decode(thumbnail.Content);
            var actual = decoded.GetPixel(decoded.Width / 2, decoded.Height / 2);
            Math.Abs(actual.Red - expected.Red).Should().BeLessThan(12);
            Math.Abs(actual.Green - expected.Green).Should().BeLessThan(12);
            Math.Abs(actual.Blue - expected.Blue).Should().BeLessThan(12);
            (Math.Abs(actual.Red - 30) + Math.Abs(actual.Green - 220) > 16).Should().BeTrue("the colour was converted, not copied");
        }
    }

    [Fact]
    public void Inspect_ForAnExtremelyTallImage_RefusesFromTheHeader()
    {
        var tall = TestImages.BombPng(360, 138_800);

        var inspection = _generator.Inspect(tall);

        inspection.Failure.Should().Be(ThumbnailFailure.TooLarge, "the largest thumbnail would be taller than the cap");
        _generator.Generate(tall).Thumbnails.Should().BeNull();
    }

    [Fact]
    public void Inspect_ForAProgressiveJpeg_EstimatesTheCoefficientsOfTheWholeImage()
    {
        var baseline = TestImages.Quadrants(4000, 3000, SKEncodedImageFormat.Jpeg);
        var progressive = TestImages.AsProgressiveHeader(baseline);

        var plain = _generator.Inspect(baseline);
        var estimate = _generator.Inspect(progressive);

        estimate.DecodeBytes.Should().BeGreaterThan(plain.DecodeBytes + 4000L * 3000 * 3 * 2 - 1);
    }

    [Fact]
    public void Generate_KeepsTheTransparencyOfAPng()
    {
        var result = _generator.Generate(TestImages.HalfTransparentPng(200, 100));

        using var decoded = SKBitmap.Decode(result.Thumbnails!.Single(item => item.WidthKey == 360).Content);
        decoded.GetPixel(decoded.Width / 8, decoded.Height / 2).Alpha.Should().Be(0);
        decoded.GetPixel(decoded.Width * 7 / 8, decoded.Height / 2).Alpha.Should().Be(255);
    }

    [Fact]
    public void Generate_ForAMultiFrameGif_UsesTheFirstFrameOnly()
    {
        var gif = TestImages.Gif(200, 100, 0, 1, 2);
        using (var codec = SKCodec.Create(new MemoryStream(gif)))
        {
            codec.FrameCount.Should().Be(3, "the source really has three frames");
        }

        var result = _generator.Generate(gif);

        result.Failure.Should().BeNull();
        foreach (var thumbnail in result.Thumbnails!)
        {
            using var decoded = SKBitmap.Decode(thumbnail.Content);
            TestImages.IsNear(decoded.GetPixel(decoded.Width / 2, decoded.Height / 2), TestImages.Red).Should().BeTrue("the first frame is red, the others are green and blue");
        }
    }

    [Fact]
    public void Generate_ForAWebp_Works()
    {
        var result = _generator.Generate(TestImages.Quadrants(500, 500, SKEncodedImageFormat.Webp));

        result.Thumbnails!.Select(thumbnail => thumbnail.Width).Should().Equal(64, 360);
    }

    [Fact]
    public void Inspect_ForAnImageOverFiftyMegapixels_RefusesFromTheHeaderWithoutDecoding()
    {
        // 10,000 x 10,000 = 100 megapixels in about 12 kB of data: a decompression bomb. Nothing may be decoded (the answer is immediate and no budget is needed).
        var bomb = TestImages.BombPng(10_000, 10_000);
        bomb.Length.Should().BeLessThan(100_000);

        var inspection = _generator.Inspect(bomb);
        var result = _generator.Generate(bomb);

        inspection.Failure.Should().Be(ThumbnailFailure.TooLarge);
        (inspection.Width * inspection.Height).Should().Be(100_000_000);
        result.Failure.Should().Be(ThumbnailFailure.TooLarge);
        result.Thumbnails.Should().BeNull();
    }

    [Fact]
    public void Inspect_ForAnImageAtTheLimit_IsAcceptedAndEstimatesTheDecode()
    {
        // 50,000,000 pixels exactly (10,000 x 5,000), still tiny: allowed, and the estimate is what a full decode of a PNG holds (4 bytes a pixel).
        var png = TestImages.BombPng(10_000, 5_000);

        var inspection = _generator.Inspect(png);

        inspection.Failure.Should().BeNull();
        inspection.DecodeBytes.Should().BeGreaterThanOrEqualTo(200_000_000);
    }

    [Fact]
    public void Generate_ForATruncatedJpeg_FailsAsCorruptAndNeverReturnsAHalfImage()
    {
        var jpeg = TestImages.Photo(1200, 900, SKEncodedImageFormat.Jpeg);

        var result = _generator.Generate(jpeg.AsMemory(0, jpeg.Length / 2));

        result.Failure.Should().Be(ThumbnailFailure.Corrupt);
        result.Thumbnails.Should().BeNull();
    }

    [Fact]
    public void Generate_ForGarbageAfterAPngSignature_FailsAsCorrupt()
    {
        byte[] garbage = [.. new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, .. Encoding.ASCII.GetBytes(new string('a', 600))];

        _generator.Generate(garbage).Failure.Should().Be(ThumbnailFailure.Corrupt);
    }

    [Theory]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"><script>alert(1)</script></svg>")]
    [InlineData("%PDF-1.7 not an image")]
    [InlineData("MZ this is an executable")]
    public void Generate_ForSomethingThatIsNotARasterImage_IsUnsupported(string content)
    {
        var result = _generator.Generate(Encoding.UTF8.GetBytes(content));

        result.Failure.Should().Be(ThumbnailFailure.Unsupported);
    }

    [Fact]
    public void Generate_ForAnImageWhoseSignatureLiesAboutItsFormat_IsNotDecodedAsSomethingElse()
    {
        // A PNG signature followed by a JPEG body is not an image either of the two decoders accepts.
        var jpeg = TestImages.Quadrants(100, 100, SKEncodedImageFormat.Jpeg);
        byte[] mixed = [.. new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, .. jpeg];

        _generator.Generate(mixed).Failure.Should().NotBeNull();
    }
}
