using System.Globalization;

namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>One person's answer of the off-hours check: never the time zone, only what a composer needs to warn and to offer "send at the start of working hours".</summary>
internal sealed record RecipientHours(Guid AccountId, bool OutsideHours, string? LocalTime, DateTimeOffset? NextStart);

/// <summary>
/// The off-hours rule of Phase 2 (docs/contracts/phase-2.md, flow 5 "Off-hours warning"): outside working hours means 22:00 up to (not including) 07:00 in the person's
/// own time zone. A person without a known (or a readable) zone is never outside hours, so nobody is warned on a guess.
/// </summary>
internal static class OffHours
{
    public const int StartHour = 7;
    public const int EndHour = 22;
    private const int MaxZoneIdLength = 64;

    public static RecipientHours Evaluate(Guid accountId, string? zoneId, DateTimeOffset now)
    {
        if (!TryZone(zoneId, out var zone))
        {
            return new RecipientHours(accountId, false, null, null);
        }

        var local = TimeZoneInfo.ConvertTime(now, zone);
        var localTime = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Hour is >= StartHour and < EndHour)
        {
            return new RecipientHours(accountId, false, localTime, null);
        }

        // The next 07:00 on the person's wall clock: this morning before 07:00, tomorrow's from 22:00 on.
        var day = local.Hour < StartHour ? local.Date : local.Date.AddDays(1);
        var start = new DateTime(day.Year, day.Month, day.Day, StartHour, 0, 0, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(start))
        {
            // A clock that skips 07:00 (a spring-forward gap) starts the day at the first valid minute.
            start = start.AddHours(1);
        }

        // At an ambiguous 07:00 (a fall-back overlap) the first of the two is the start.
        var offset = zone.IsAmbiguousTime(start) ? zone.GetAmbiguousTimeOffsets(start).Max() : zone.GetUtcOffset(start);
        return new RecipientHours(accountId, true, localTime, new DateTimeOffset(start, offset).ToUniversalTime());
    }

    private static bool TryZone(string? zoneId, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(zoneId) || zoneId.Length > MaxZoneIdLength)
        {
            return false;
        }

        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }
    }
}
