using System.Globalization;
using System.Text;

namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>
/// The <c>Content-Disposition</c> an object is stored with (docs/contracts/phase-2.md, flow 6): always <c>attachment</c>, with the file's name so a download is
/// saved under it although the name never appears in a URL or a log. The header is built from a validated name (<see cref="FileName"/>) and is pure ASCII:
/// <c>filename</c> is a quoted fallback (every character outside letters, digits, space and <c>. - _ ( ) [ ] , +</c> becomes <c>_</c>, Latin letters lose their accents)
/// and <c>filename*</c> is the RFC 5987/8187 form with every other byte percent-encoded, so quotes, backslashes, control characters, bidirectional
/// overrides, line breaks and non-ASCII text can neither end the value nor start another header.
/// </summary>
internal static class DownloadDisposition
{
    /// <summary>What a download without a stored name answers: still never inline.</summary>
    public const string Plain = "attachment";

    public static string For(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return $"attachment; filename=\"{Fallback(name)}\"; filename*=UTF-8''{PercentEncode(name)}";
    }

    internal static string Fallback(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var rune in name.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            var value = rune.Value;
            if (value == 0x0131)
            {
                builder.Append('i'); // dotless i does not decompose
            }
            else if (value == 0x0130)
            {
                builder.Append('I');
            }
            else if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark)
            {
                // The accent of a decomposed letter: dropped.
            }
            else if (value < 0x80 && (char.IsAsciiLetterOrDigit((char)value) || " .-_()[],+".Contains((char)value, StringComparison.Ordinal)))
            {
                builder.Append((char)value);
            }
            else
            {
                builder.Append('_');
            }
        }

        return builder.Length == 0 ? "file" : builder.ToString();
    }

    internal static string PercentEncode(string name)
    {
        var builder = new StringBuilder(name.Length * 3);
        Span<byte> bytes = stackalloc byte[4];
        foreach (var rune in name.EnumerateRunes())
        {
            var count = rune.EncodeToUtf8(bytes);
            foreach (var value in bytes[..count])
            {
                if (value < 0x80 && (char.IsAsciiLetterOrDigit((char)value) || "!#$&+-.^_`|~".Contains((char)value, StringComparison.Ordinal)))
                {
                    builder.Append((char)value);
                }
                else
                {
                    builder.Append('%').Append(value.ToString("X2", CultureInfo.InvariantCulture));
                }
            }
        }

        return builder.ToString();
    }
}
