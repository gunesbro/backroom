using System.Text;

namespace Backroom.Modules.Organization.Infrastructure;

/// <summary>The folding of a name search, the same on both sides: the query here, <c>lower(translate(normalize(display_name, NFC), 'İIı-', 'iii ') COLLATE "und-x-icu")</c> in the statement.</summary>
internal static class NameSearch
{
    /// <summary>Normalized to NFC; a hyphen becomes a space (words split at both), <c>İ</c>, <c>I</c> and <c>ı</c> become <c>i</c> whatever the culture, the rest is lower-cased by the invariant culture.</summary>
    public static string Fold(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            builder.Append(rune.Value switch
            {
                'İ' or 'I' or 'ı' => "i",
                '-' => " ",
                _ => Rune.ToLowerInvariant(rune).ToString(),
            });
        }

        return builder.ToString();
    }

    /// <summary>Escapes <c>\</c>, <c>%</c> and <c>_</c> for a <c>LIKE</c> pattern written with <c>ESCAPE '\'</c>.</summary>
    public static string EscapeLike(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
    }
}
