namespace Backroom.ArchitectureTests;

/// <summary>
/// Uploaded images are untrusted input (docs/contracts/phase-2.md, flow 6, step 3 and security point 14): only the Files module's infrastructure decodes them, behind
/// <c>IThumbnailGenerator</c> and its header and size limits. No other assembly may use an image library, and ImageSharp (a commercial license, CLAUDE.md "Libraries") and
/// <c>System.Drawing.Common</c> (Windows only) are not used anywhere.
/// </summary>
public static class ImageDecodingUsageRules
{
    public const string FilesInfrastructure = "Backroom.Modules.Files.Infrastructure";

    /// <summary>Assembly or package name prefixes of image decoding libraries.</summary>
    public static IReadOnlyCollection<string> ImageLibraryPrefixes { get; } =
    [
        "SkiaSharp",
        "SixLabors",
        "Magick.NET",
        "System.Drawing.Common",
        "Svg",
    ];

    /// <summary>Libraries no assembly may use at all.</summary>
    public static IReadOnlyCollection<string> ForbiddenPrefixes { get; } = ["SixLabors", "System.Drawing.Common"];

    public static bool IsImageLibrary(string name) => Matches(ImageLibraryPrefixes, name);

    public static IReadOnlyList<string> FindViolations(string assemblyName, IEnumerable<string> referencedNames)
    {
        var allowed = string.Equals(assemblyName, FilesInfrastructure, StringComparison.Ordinal);
        return referencedNames
            .Where(name => Matches(ForbiddenPrefixes, name) || (!allowed && IsImageLibrary(name)))
            .Select(name => $"{assemblyName} must not use {name}; only {FilesInfrastructure} decodes images, and never with ImageSharp or System.Drawing.Common.")
            .ToList();
    }

    private static bool Matches(IEnumerable<string> prefixes, string name) =>
        prefixes.Any(prefix =>
            string.Equals(name, prefix, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase));
}
