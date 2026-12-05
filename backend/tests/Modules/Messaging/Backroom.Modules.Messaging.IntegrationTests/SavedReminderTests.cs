using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Reminders on saved messages (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"): the time rules of <c>remindAt</c>, the
/// reminders tab and the effect of saving, replacing and clearing a reminder.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SavedReminderTests(PostgresDatabase database, KeycloakRealm keycloak) : SavedTestBase(database, keycloak)
{
    private static readonly int[] s_notAnObject = [1, 2];

    [Fact]
    public async Task Put_WithRemindAtOnAnUnsavedMessage_SavesItWithTheReminderAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "later");
        var at = DateTimeOffset.UtcNow.AddHours(3);

        using var response = await PutSavedAsync(organizationId, messageId, Bob, new { remindAt = Iso(at) });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        DateTimeOffset.Parse((await ReadJsonAsync(response))["remindAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture)
            .Should().BeCloseTo(at, TimeSpan.FromSeconds(1));
        (await RowAsync(organizationId, bobId, messageId)).Should().Match<SavedRow?>(row => row!.RemindAt != null && row.RemindedAt == null);
        (await MessageInListAsync(organizationId, channelId, messageId, Bob))["saved"]!["remindAt"].Should().NotBeNull();
    }

    [Fact]
    public async Task Put_ZoneOffsetTimes_AreTheSameInstantAsUtcAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "later");
        var at = DateTimeOffset.UtcNow.AddHours(5);

        await SaveAsync(organizationId, messageId, Bob, new { remindAt = at.ToOffset(TimeSpan.FromHours(3)).ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture) });

        var row = await RowAsync(organizationId, bobId, messageId);
        row!.RemindAt.Should().BeCloseTo(at, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Put_WithoutRemindAt_KeepsTheReminderAndNullClearsItAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "later");
        await SaveAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromHours(2)) });

        using var keep = await PutSavedAsync(organizationId, messageId, Bob);
        (await ReadJsonAsync(keep))["remindAt"].Should().NotBeNull("an absent field keeps what there is");
        using var clear = await PutSavedAsync(organizationId, messageId, Bob, new { remindAt = (string?)null });

        clear.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(clear))["remindAt"].Should().BeNull();
        (await RowAsync(organizationId, bobId, messageId)).Should().Be(new SavedRow(null, null), "the message stays saved");
        Publisher.SavedChanges.Should().HaveCount(2, "the save with a reminder and the clear; the keep changed nothing");
    }

    [Theory]
    [InlineData("tooSoon", "remind_at")]
    [InlineData("past", "remind_at")]
    [InlineData("tooFar", "remind_at")]
    [InlineData("noZone", "remind_at")]
    [InlineData("notText", "remind_at")]
    [InlineData("gibberish", "remind_at")]
    public async Task Put_WithAnInvalidRemindAt_Is400WithTheReasonAndChangesNothingAsync(string kind, string reason)
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "later");
        object remindAt = kind switch
        {
            "tooSoon" => In(TimeSpan.FromSeconds(20)),
            "past" => In(TimeSpan.FromHours(-1)),
            "tooFar" => In(TimeSpan.FromDays(367)),
            // Two days ahead in every zone of the world, so the refusal cannot depend on the machine's zone.
            "noZone" => DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            "notText" => 12345,
            _ => "tomorrow at nine",
        };

        using var response = await PutSavedAsync(organizationId, messageId, Bob, new { remindAt });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await ReadJsonAsync(response);
        body["code"]!.GetValue<string>().Should().Be("messaging.saved_invalid");
        body["reason"]!.GetValue<string>().Should().Be(reason);
        (await RowAsync(organizationId, bobId, messageId)).Should().BeNull("a refused request does not even save");
    }

    [Fact]
    public async Task Put_ABodyThatIsNotAnObject_Is400WithReasonBodyAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "later");

        using var response = await PutSavedAsync(organizationId, messageId, Bob, s_notAnObject);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response))["reason"]!.GetValue<string>().Should().Be("body");
    }

    [Fact]
    public async Task Put_ReminderAtTheEdgesOfTheRange_IsAcceptedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "later");

        using var soon = await PutSavedAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromMinutes(2)) });
        using var far = await PutSavedAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromDays(365)) });

        soon.StatusCode.Should().Be(HttpStatusCode.OK);
        far.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Put_ANewReminderAfterTheOldOneFired_ArmsItAgainAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "later");
        await SaveAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromHours(2)) });
        await ExecuteAsync("UPDATE messaging.saved_items SET reminded_at = now() WHERE message_id = $1", messageId);
        (await MessageInListAsync(organizationId, channelId, messageId, Bob))["saved"]!.AsObject().Should().BeEmpty("a fired reminder is no pending reminder");

        await SaveAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromHours(5)) });

        (await RowAsync(organizationId, bobId, messageId))!.RemindedAt.Should().BeNull();
    }
}
