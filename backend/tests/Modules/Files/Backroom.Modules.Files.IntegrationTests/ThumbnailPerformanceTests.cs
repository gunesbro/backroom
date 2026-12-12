using System.Diagnostics;
using AwesomeAssertions;
using SkiaSharp;
using Backroom.Modules.Files.Application.Thumbnails;
using Backroom.Modules.Files.Infrastructure.Thumbnails;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>
/// The performance budget of thumbnails (docs/contracts/phase-2.md, "Performance": p95 5 s for images up to 20 megapixels) and the memory a decode holds, measured on the decoder alone
/// (storage and database are not involved: they move a few small objects). The numbers are written to the test output.
/// </summary>
[Trait("Category", "Performance")]
public sealed class ThumbnailPerformanceTests
{
    private const int Runs = 12;

    private readonly SkiaThumbnailGenerator _generator = new();

    [Theory]
    [InlineData("jpeg", 5000, 4000)]
    [InlineData("png", 5000, 4000)]
    [InlineData("webp", 5000, 4000)]
    public async Task Generate_ForA20MegapixelImage_StaysInsideTheFiveSecondBudgetAsync(string format, int width, int height)
    {
        var encoded = format switch
        {
            "jpeg" => SKEncodedImageFormat.Jpeg,
            "png" => SKEncodedImageFormat.Png,
            _ => SKEncodedImageFormat.Webp,
        };
        var source = TestImages.Photo(width, height, encoded, quality: 85);
        _generator.Generate(source).Failure.Should().BeNull("a warm-up run");

        var times = new List<double>(Runs);
        long peak = 0;
        for (var run = 0; run < Runs; run++)
        {
            GC.Collect();
            var before = Process.GetCurrentProcess().WorkingSet64;
            using var sampler = new PeakSampler();
            var stopwatch = Stopwatch.StartNew();
            var result = await Task.Run(() => _generator.Generate(source), TestContext.Current.CancellationToken);
            stopwatch.Stop();
            result.Failure.Should().BeNull();
            times.Add(stopwatch.Elapsed.TotalMilliseconds);
            peak = Math.Max(peak, sampler.Peak - before);
        }

        times.Sort();
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        Report($"THUMBNAIL-PERF {format} {width}x{height} source={source.Length / 1024} KiB median={times[times.Count / 2]:F0} ms p95={p95:F0} ms max={times[^1]:F0} ms peak-extra-working-set={peak / (1024 * 1024)} MiB");
        p95.Should().BeLessThan(5000);
    }

    [Theory]
    [InlineData("png-50mp")]
    [InlineData("png-interlaced-8bit")]
    [InlineData("png-interlaced-16bit")]
    [InlineData("jpeg-progressive")]
    [InlineData("jpeg-one-scan-per-component")]
    [InlineData("jpeg-baseline")]
    [InlineData("gif-49mp")]
    [InlineData("webp-lossless-20mp")]
    [InlineData("webp-lossy-alpha")]
    [InlineData("webp-lossy")]
    [InlineData("png-tall")]
    public async Task Generate_OfTheWorstImagesOfEachFormat_StaysWithinItsEstimatedMemoryAsync(string kind)
    {
        // The worst case the limits allow for each format, decoded for real. The job reserves the estimate from the budget, so a decode that needs more would break the memory bound.
        var source = kind switch
        {
            "png-50mp" => TestImages.ZeroPng(10_000, 5_000, 8, 6, false),
            "png-interlaced-8bit" => TestImages.ZeroPng(8_000, 6_200, 8, 6, true),
            "png-interlaced-16bit" => TestImages.ZeroPng(8_000, 6_200, 16, 6, true),
            "jpeg-progressive" => TestImages.AsProgressiveHeader(TestImages.Quadrants(8_000, 6_200, SKEncodedImageFormat.Jpeg)),
            "jpeg-one-scan-per-component" => TestImages.AsSingleComponentScan(TestImages.Quadrants(8_000, 6_200, SKEncodedImageFormat.Jpeg)),
            "jpeg-baseline" => TestImages.Quadrants(8_000, 6_200, SKEncodedImageFormat.Jpeg),
            "gif-49mp" => TestImages.Gif(7_000, 7_000, 0, 1),
            "webp-lossless-20mp" => LosslessWebp(5_000, 4_000),
            "webp-lossy-alpha" => TestImages.LossyWebpWithAlpha(8_000, 6_200),
            "webp-lossy" => TestImages.Quadrants(8_000, 6_200, SKEncodedImageFormat.Webp),
            _ => TestImages.BombPng(360, 138_800),
        };
        var inspection = _generator.Inspect(source);
        var refused = kind is "png-tall" or "png-interlaced-16bit";
        if (refused)
        {
            inspection.Failure.Should().Be(ThumbnailFailure.TooLarge, "refused before anything is decoded");
        }
        else
        {
            inspection.Failure.Should().BeNull();
        }

        GC.Collect();
        var before = Process.GetCurrentProcess().WorkingSet64;
        using var sampler = new PeakSampler();
        var stopwatch = Stopwatch.StartNew();
        var result = await Task.Run(() => _generator.Generate(source), TestContext.Current.CancellationToken);
        stopwatch.Stop();

        var extra = sampler.Peak - before;
        Report($"THUMBNAIL-MEMORY {kind} source={source.Length / 1024} KiB time={stopwatch.Elapsed.TotalMilliseconds:F0} ms peak-extra-working-set={extra / (1024 * 1024)} MiB estimate={inspection.DecodeBytes / (1024 * 1024)} MiB result={(result.Failure?.ToString() ?? "made")}");
        if (!refused)
        {
            extra.Should().BeLessThan(inspection.DecodeBytes + (16L * 1024 * 1024), "the estimate the memory budget uses holds");
        }
        else
        {
            extra.Should().BeLessThan(32L * 1024 * 1024, "nothing is decoded");
        }
    }

    private static byte[] LosslessWebp(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint { Color = new SKColor(200, 100, 50) };
            canvas.DrawRect(0, 0, width / 2, height, paint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var pixmap = image.PeekPixels();
        using var data = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 100));
        return data!.ToArray();
    }

    // The numbers go to the output and to a file next to the test assembly (the runner shows output of failing tests only).
    private static void Report(string line)
    {
        Console.WriteLine(line);
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "thumbnail-perf.txt"), line + Environment.NewLine);
    }

    /// <summary>Samples the process working set while it runs.</summary>
    private sealed class PeakSampler : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _task;
        private long _peak;

        public PeakSampler()
        {
            _peak = Process.GetCurrentProcess().WorkingSet64;
            _task = Task.Run(async () =>
            {
                using var process = Process.GetCurrentProcess();
                while (!_stop.IsCancellationRequested)
                {
                    process.Refresh();
                    var current = process.WorkingSet64;
                    if (current > Interlocked.Read(ref _peak))
                    {
                        Interlocked.Exchange(ref _peak, current);
                    }

                    try
                    {
                        await Task.Delay(10, _stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            });
        }

        public long Peak => Interlocked.Read(ref _peak);

        public void Dispose()
        {
            _stop.Cancel();
            _task.Wait();
            _stop.Dispose();
        }
    }
}
