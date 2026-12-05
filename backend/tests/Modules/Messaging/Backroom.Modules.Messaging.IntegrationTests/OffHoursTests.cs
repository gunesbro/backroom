using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Scheduled;
using Backroom.Testing;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>The off-hours rule on its own (docs/contracts/phase-2.md, "Server details (step 18)"): 22:00 up to 07:00 on the person's wall clock, DST and Turkish culture included.</summary>
public sealed class OffHoursTests
{
    private static readonly Guid s_account = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Theory]
    [InlineData(2026, 12, 10, 3, 59, true)] // 06:59 in Istanbul
    [InlineData(2026, 12, 10, 4, 0, false)] // 07:00
    [InlineData(2026, 12, 10, 18, 59, false)] // 21:59
    [InlineData(2026, 12, 10, 19, 0, true)] // 22:00
    public void Evaluate_AtTheEdgesOfWorkingHours_FollowsTheWallClock(int year, int month, int day, int hour, int minute, bool outside)
    {
        var hours = OffHours.Evaluate(s_account, "Europe/Istanbul", new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero));

        hours.OutsideHours.Should().Be(outside);
        (hours.NextStart is not null).Should().Be(outside);
    }

    [Fact]
    public void Evaluate_AcrossSpringForward_StartsAtSevenInTheNewOffset()
    {
        // 2026-03-08 in New York: the clocks jump from 02:00 EST to 03:00 EDT. 00:30 EST (05:30 UTC) is outside hours; 07:00 that day is EDT (UTC-4).
        var hours = OffHours.Evaluate(s_account, "America/New_York", new DateTimeOffset(2026, 3, 8, 5, 30, 0, TimeSpan.Zero));

        hours.OutsideHours.Should().BeTrue();
        hours.LocalTime.Should().Be("00:30");
        hours.NextStart.Should().Be(new DateTimeOffset(2026, 3, 8, 11, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Evaluate_AcrossFallBack_StartsAtSevenInTheNewOffset()
    {
        // 2026-11-01 in New York: the clocks go back from 02:00 EDT to 01:00 EST. 23:00 EDT on 31 October (03:00 UTC) is outside; 07:00 on 1 November is EST (UTC-5).
        var hours = OffHours.Evaluate(s_account, "America/New_York", new DateTimeOffset(2026, 11, 1, 3, 0, 0, TimeSpan.Zero));

        hours.OutsideHours.Should().BeTrue();
        hours.NextStart.Should().Be(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Evaluate_FromTwentyTwoOn_NamesTomorrowsStart()
    {
        var hours = OffHours.Evaluate(s_account, "Europe/Istanbul", new DateTimeOffset(2026, 12, 31, 19, 30, 0, TimeSpan.Zero));

        hours.NextStart.Should().Be(new DateTimeOffset(2027, 1, 1, 4, 0, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Mars/Olympus")]
    public void Evaluate_WithoutAReadableZone_NeverWarns(string? zone)
    {
        var hours = OffHours.Evaluate(s_account, zone, new DateTimeOffset(2026, 12, 10, 23, 0, 0, TimeSpan.Zero));

        hours.Should().Be(new RecipientHours(s_account, false, null, null));
    }

    [Fact]
    public void Evaluate_UnderTurkishCulture_FormatsTheLocalTimeTheSame()
    {
        using var scope = CultureScope.Turkish();

        var hours = OffHours.Evaluate(s_account, "Europe/Istanbul", new DateTimeOffset(2026, 12, 10, 20, 5, 0, TimeSpan.Zero));

        hours.LocalTime.Should().Be("23:05");
    }
}
