using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>The lower-case names kinds are stored and sent as.</summary>
internal static class FileKindNames
{
    public static string Of(FileKind kind) => kind switch
    {
        FileKind.Document => "document",
        FileKind.Image => "image",
        FileKind.Spreadsheet => "spreadsheet",
        FileKind.Archive => "archive",
        FileKind.Other => "other",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown file kind."),
    };

    /// <summary>The kind a filter names (exactly the lower-case names, nothing else); false for any other text.</summary>
    public static bool TryParse(string? value, out FileKind kind)
    {
        foreach (var candidate in Enum.GetValues<FileKind>())
        {
            if (string.Equals(value, Of(candidate), StringComparison.Ordinal))
            {
                kind = candidate;
                return true;
            }
        }

        kind = default;
        return false;
    }

    public static FileKind Parse(string value) => value switch
    {
        "document" => FileKind.Document,
        "image" => FileKind.Image,
        "spreadsheet" => FileKind.Spreadsheet,
        "archive" => FileKind.Archive,
        "other" => FileKind.Other,
        _ => throw new InvalidOperationException("A stored file has an unknown kind."),
    };
}
