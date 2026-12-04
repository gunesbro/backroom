using System.Text;

namespace Backroom.Modules.Organization.Infrastructure;

/// <summary>The folding of a name search, the same on both sides: the query here, <c>lower(translate(display_name, 'İIı', 'iii'))</c> in the statement.</summary>
internal static class NameSearch
{
    /// <summary>Normalized to NFC; <c>İ</c>, <c>I</c> and <c>ı</c> become <c>i</c> whatever the culture, the rest is lower-cased by the invariant culture.</summary>
    public static string Fold(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            builder.Append(rune.Value is 'İ' or 'I' or 'ı'
                ? 'i'
                : Rune.ToLowerInvariant(rune).ToString());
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
