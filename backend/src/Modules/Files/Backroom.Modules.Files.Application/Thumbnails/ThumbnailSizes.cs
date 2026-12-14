namespace Backroom.Modules.Files.Application.Thumbnails;

/// <summary>
/// The thumbnail widths of image files (docs/contracts/phase-2.md, flow 6, step 3 and "Server details (step 25, thumbnails)"): 64 and 360 pixels wide.
/// A thumbnail's key is derived from the file's storage key, so ids are all it contains and cleanup can name the objects without reading rows.
/// </summary>
internal static class ThumbnailSizes
{
    /// <summary>The widths, smallest first.</summary>
    public static readonly IReadOnlyList<int> All = [64, 360];

    public static bool IsValid(int width) => width is 64 or 360;

    /// <summary>The object key of a thumbnail of the file stored under <paramref name="storageKey"/>; <c>{orgId}/{fileId}.t{width}</c>.</summary>
    public static string Key(string storageKey, int width)
    {
        ArgumentException.ThrowIfNullOrEmpty(storageKey);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{storageKey}.t{width}");
    }
}
