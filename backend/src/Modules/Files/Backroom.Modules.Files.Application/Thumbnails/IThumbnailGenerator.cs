namespace Backroom.Modules.Files.Application.Thumbnails;

/// <summary>
/// Makes the thumbnails of an image (docs/contracts/phase-2.md, "Server details (step 25, thumbnails)"). The input is untrusted: an implementation checks the header's dimensions
/// before it decodes, decodes the first frame only, applies the orientation, never enlarges, and writes new WebP files that carry no metadata of the source.
/// </summary>
internal interface IThumbnailGenerator
{
    /// <summary>The most pixels an image may have (50 megapixels).</summary>
    public const long MaxPixels = 50_000_000;

    /// <summary>The tallest the largest (360 wide) thumbnail may be, in pixels; a taller one (an extremely narrow image) gets no thumbnail, decided from the header.</summary>
    public const int MaxThumbnailHeight = 4096;

    /// <summary>The most memory one decode may need (the estimate of <see cref="ThumbnailInspection.DecodeBytes"/>); an image that needs more gets no thumbnail.</summary>
    public const long MaxDecodeBytes = 512L * 1024 * 1024;

    /// <summary>The most bytes of source an image may have; larger objects get no thumbnail.</summary>
    public const long MaxSourceBytes = 50L * 1024 * 1024;

    /// <summary>
    /// Decodes <paramref name="source"/> and returns a thumbnail for every width of <see cref="ThumbnailSizes.All"/>, or the reason there are none. Blocking and CPU
    /// bound; the caller runs it off the request path and bounds how many run at once.
    /// </summary>
    ThumbnailResult Generate(ReadOnlyMemory<byte> source);

    /// <summary>
    /// Reads only the header: the dimensions, and the memory a decode needs (so the caller can wait for room before it decodes). Nothing is decoded. A source that is not a
    /// supported image, is over <see cref="MaxPixels"/> or has a damaged header is a failure.
    /// <paramref name="partial"/> says that <paramref name="source"/> is only the start of the file: what is stored after the pixels (the orientation of a WebP) is unknown, so the answer
    /// covers every possibility (it refuses only what no orientation could accept and estimates the larger need).
    /// </summary>
    ThumbnailInspection Inspect(ReadOnlyMemory<byte> source, bool partial = false);
}

/// <summary>One finished thumbnail: the requested width (<see cref="WidthKey"/>), its real size and the WebP bytes.</summary>
internal sealed record GeneratedThumbnail(int WidthKey, int Width, int Height, byte[] Content);

/// <summary>Why an image got no thumbnail. All of them are final: the same bytes fail again.</summary>
internal enum ThumbnailFailure
{
    /// <summary>Not a format the sniffing recognises as a raster image, or no decoder for it.</summary>
    Unsupported,

    /// <summary>More than <see cref="IThumbnailGenerator.MaxPixels"/> (decided from the header, nothing was decoded) or an empty image.</summary>
    TooLarge,

    /// <summary>The header or the pixel data is damaged or cut off.</summary>
    Corrupt,
}

/// <summary>The thumbnails of an image, or the reason it has none.</summary>
internal sealed class ThumbnailResult
{
    private ThumbnailResult(IReadOnlyList<GeneratedThumbnail>? thumbnails, ThumbnailFailure? failure, long pixels)
    {
        Thumbnails = thumbnails;
        Failure = failure;
        Pixels = pixels;
    }

    public IReadOnlyList<GeneratedThumbnail>? Thumbnails { get; }

    public ThumbnailFailure? Failure { get; }

    /// <summary>The pixels the header declared (0 when unknown).</summary>
    public long Pixels { get; }

    public static ThumbnailResult Success(IReadOnlyList<GeneratedThumbnail> thumbnails, long pixels) => new(thumbnails, null, pixels);

    public static ThumbnailResult Failed(ThumbnailFailure failure, long pixels = 0) => new(null, failure, pixels);
}

/// <summary>The header of an image: its size and what decoding it for thumbnails holds in memory, or why it cannot be decoded.</summary>
internal readonly record struct ThumbnailInspection(long Width, long Height, long DecodeBytes, ThumbnailFailure? Failure)
{
    public static ThumbnailInspection Failed(ThumbnailFailure failure, long width = 0, long height = 0) => new(width, height, 0, failure);
}
