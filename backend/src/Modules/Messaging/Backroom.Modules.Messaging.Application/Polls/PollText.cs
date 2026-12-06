using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>
/// The texts of a poll (docs/contracts/phase-2.md, flow 4): trimmed, NFC, no lone surrogates, no control characters. The question may hold line breaks (as a
/// message text does) and has 1 to 300 characters; an option is one line of 1 to 100 characters. Lengths are counted after normalization.
/// </summary>
internal static class PollText
{
    public const int MaxQuestionLength = 300;

    public const int MaxOptionLength = 100;

    public static bool TryPrepareQuestion(string? raw, [NotNullWhen(true)] out string? text) => TryPrepare(raw, MaxQuestionLength, allowLayoutControls: true, out text);

    public static bool TryPrepareOption(string? raw, [NotNullWhen(true)] out string? text) => TryPrepare(raw, MaxOptionLength, allowLayoutControls: false, out text);

    /// <summary>The text without Cf (format) characters: what is compared for duplicates and what must not be empty. The stored text keeps them (joiners inside emoji).</summary>
    public static string WithoutFormatCharacters(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (char.GetUnicodeCategory(character) != UnicodeCategory.Format)
            {
                builder.Append(character);
            }
        }

        return builder.ToString().Trim();
    }

    private static bool TryPrepare(string? raw, int maxLength, bool allowLayoutControls, [NotNullWhen(true)] out string? text)
    {
        text = null;
        if (raw is null)
        {
            return false;
        }

        // The work is bounded first by a generous cap on the input; NFC can lengthen a string, so the limit is checked after it.
        var trimmed = raw.Trim();
        if (trimmed.Length is 0 or > 4 * 300 || !TextRules.IsClean(trimmed, allowLayoutControls))
        {
            return false;
        }

        var normalized = trimmed.Normalize(NormalizationForm.FormC);
        if (allowLayoutControls)
        {
            normalized = normalized.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        }

        // A text of invisible format characters only (zero-width spaces, bidi marks) shows as nothing: refused like an empty one.
        if (normalized.Length > maxLength || WithoutFormatCharacters(normalized).Length == 0)
        {
            return false;
        }

        text = normalized;
        return true;
    }
}
