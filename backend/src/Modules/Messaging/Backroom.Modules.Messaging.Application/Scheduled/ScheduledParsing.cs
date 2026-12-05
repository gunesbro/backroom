using System.Globalization;
using Backroom.BuildingBlocks.Domain.Errors;

namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>Reads the time and the list cursor of the scheduled-message requests; every refusal names its field by a fixed reason.</summary>
internal static class ScheduledParsing
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;
    private const int MaxTimeTextLength = 64;

    // ISO 8601 with a zone (Z or an offset), whole minutes, seconds or fractions of a second; nothing that depends on a culture or on the server's zone.
    private static readonly string[] s_isoFormats =
    [
        "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
    ];

    public static readonly Error ScheduledInvalid =
        Error.Validation("messaging.scheduled_invalid", "The scheduled message is not valid; the reason names what was refused.");

    public static bool TryTime(string? text, out DateTimeOffset time)
    {
        time = default;
        if (!HasZone(text) || text is not { Length: > 0 and <= MaxTimeTextLength }
            || !DateTimeOffset.TryParseExact(text, s_isoFormats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return false;
        }

        // The database keeps microseconds.
        time = new DateTimeOffset(parsed.UtcTicks - (parsed.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
        return true;
    }

    // A time without a zone would depend on the server's zone: the text must end in Z or an offset.
    private static bool HasZone(string? text) =>
        text is { Length: > 6 } && (text[^1] is 'Z' or 'z' || (text[^6] is '+' or '-' && text[^3] == ':'));

    /// <summary>From one minute to 120 days after <paramref name="now"/>.</summary>
    public static bool InRange(DateTimeOffset sendAt, DateTimeOffset now) =>
        sendAt >= now + ScheduledMessagesFeature.MinLead && sendAt <= now + ScheduledMessagesFeature.MaxLead;

    public static string Cursor(ScheduledEntry last) =>
        last.SendAt.UtcTicks.ToString(CultureInfo.InvariantCulture) + "_" + last.Id.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>The position <c>(send_at, id)</c> a cursor names; no cursor starts before every row.</summary>
    public static bool TryCursor(string? cursor, out DateTimeOffset sendAt, out Guid id)
    {
        sendAt = DateTimeOffset.MinValue;
        id = Guid.Empty;
        if (cursor is null)
        {
            return true;
        }

        var parts = cursor.Split('_');
        if (cursor.Length > 80 || parts.Length != 2
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.Ticks
            || !Guid.TryParseExact(parts[1], "N", out id))
        {
            return false;
        }

        sendAt = new DateTimeOffset(ticks, TimeSpan.Zero);
        return true;
    }
}
