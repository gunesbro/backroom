using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Phase 2 step 10 (docs/contracts/phase-2.md, flow 2 "Pins and saved messages"): <c>PUT</c> and <c>DELETE .../messages/{id}/pin</c> and
/// <c>GET .../conversations/{id}/pins</c> with <c>Features:MessagePins</c> on. Both writes are idempotent; a real change takes the next
/// change number and announces <c>PinChanged</c>; at most 100 pins per conversation hold under concurrency; the privacy rules of reads hold for
/// writes and for the list.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class MessagePinTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private static readonly string s_epoch = TestCellEpoch.Initial.ToString(CultureInfo.InvariantCulture);

    protected override bool MessageEditEnabled => true;

    protected override bool MessagePinsEnabled => true;

    [Fact]
    public async Task Put_NewPin_StoresItTakesTheNextChangeNumberAndAnnouncesItAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var alice = await AccountAsync(Alice);
        var messageId = await SendAsync(organizationId, channelId, "hello");

        using var response = await PinAsync(organizationId, messageId, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT conversation_id, pinned_by FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(channelId, alice);
        (await QuerySingleAsync("SELECT version_seq, seq FROM messaging.messages WHERE id = $1", messageId)).Should().Equal(2L, 1L);
        (await QuerySingleAsync("SELECT change_seq, last_message_seq FROM messaging.conversations WHERE id = $1", channelId)).Should().Equal(2L, 1L);
        var live = Publisher.Pins.Should().ContainSingle().Which;
        live.Should().BeEquivalentTo(new Backroom.Modules.Realtime.Contracts.PinChangedPayload(organizationId, channelId, messageId, 2, 2, live.Pinned, s_epoch));
        live.Pinned.Should().NotBeNull();
        live.Pinned!.By.Should().Be(alice);
        DateTimeOffset.Parse(live.Pinned.At, CultureInfo.InvariantCulture).Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        (await OutboxAsync(organizationId)).Should().NotContain(entry => entry.Type.Contains("pin", StringComparison.Ordinal), "the contract lists no integration event for pins");
    }

    [Fact]
    public async Task Put_ThePinAgain_ChangesNothingAndAnnouncesNothingAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "hello");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using var again = await PinAsync(organizationId, messageId, Alice);

        again.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId)).Should().Equal(2L);
        (await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channelId)).Should().Equal(2L);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(1L);
        Publisher.Pins.Should().HaveCount(1);
    }

    [Fact]
    public async Task Delete_ExistingPin_RemovesItBumpsTheVersionAndAnnouncesItAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "hello");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using var response = await UnpinAsync(organizationId, messageId, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(0L);
        (await QuerySingleAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId)).Should().Equal(3L);
        (await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channelId)).Should().Equal(3L);
        Publisher.Pins.Select(pin => pin.ChangeSeq).Should().Equal(2L, 3L);
        Publisher.Pins.Select(pin => pin.Pinned is null).Should().Equal(false, true);
    }

    [Fact]
    public async Task Delete_ThatIsNotPinned_ChangesNothingAndAnnouncesNothingAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "hello");

        using var response = await UnpinAsync(organizationId, messageId, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channelId)).Should().Equal(1L);
        Publisher.Pins.Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_ByAnotherMemberWithThePermission_RemovesThePinAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        using (await SendAsync(HttpMethod.Post, $"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, null))
        {
        }

        var messageId = await SendAsync(organizationId, channelId, "hello");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using var response = await UnpinAsync(organizationId, messageId, Bob);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(0L);
    }

    [Fact]
    public async Task Put_ForAnUnknownMessage_IsNotFoundAsync()
    {
        var (organizationId, _) = await ChannelAsync();

        using var put = await PinAsync(organizationId, Guid.CreateVersion7(), Alice);
        using var delete = await UnpinAsync(organizationId, Guid.CreateVersion7(), Alice);

        put.StatusCode.Should().Be(HttpStatusCode.NotFound);
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(put)).Should().Be("messaging.message_not_found");
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task PutDeleteAndList_OnAnotherOrganization_AreNotFoundAsync()
    {
        var (organizationId, _) = await ChannelAsync();
        var otherOrganization = await ProvisionForAsync(Bob);
        var otherChannel = await CreateChannelAsync(otherOrganization, Bob, "Elsewhere");
        var foreignMessage = await SendAsync(otherOrganization, otherChannel, "not yours", Bob);
        using (await PinAsync(otherOrganization, foreignMessage, Bob))
        {
        }

        using var put = await PinAsync(organizationId, foreignMessage, Alice);
        using var delete = await UnpinAsync(organizationId, foreignMessage, Alice);
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{otherChannel}/pins", Alice);

        foreach (var response in new[] { put, delete })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.message_not_found");
        }

        list.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await list.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("not yours");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", foreignMessage)).Should().Equal(1L);
    }

    [Fact]
    public async Task Put_ForADeletedMessage_IsNotFoundAndStoresNothingAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "gone soon");
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}", Alice, null))
        {
        }

        using var response = await PinAsync(organizationId, messageId, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(response)).Should().Be("messaging.message_not_found");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(0L);
    }

    [Fact]
    public async Task DeleteMessage_ThatIsPinned_ErasesThePinAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "pinned then deleted");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}", Alice, null))
        {
        }

        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(0L);
        var page = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/pins", Alice);
        page["items"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Put_InAnArchivedConversation_IsConflictAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "hello");
        await ExecuteAsync("UPDATE messaging.conversations SET archived_at = now() WHERE id = $1", channelId);

        using var put = await PinAsync(organizationId, messageId, Alice);
        using var delete = await UnpinAsync(organizationId, messageId, Alice);

        put.StatusCode.Should().Be(HttpStatusCode.Conflict);
        delete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(put)).Should().Be("messaging.conversation_archived");
    }

    [Fact]
    public async Task Put_ByAReaderWhoIsNotAMemberOfAPublicChannel_IsForbiddenAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var messageId = await SendAsync(organizationId, channelId, "hello");

        using var response = await PinAsync(organizationId, messageId, Bob);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(response)).Should().Be("messaging.not_a_member");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(0L);
    }

    [Fact]
    public async Task PutAndDelete_ByAMemberWithoutThePermission_AreForbiddenAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, role: null);
        using (await SendAsync(HttpMethod.Post, $"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, null))
        {
        }

        var messageId = await SendAsync(organizationId, channelId, "hello");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using var put = await PinAsync(organizationId, await SendAsync(organizationId, channelId, "second"), Bob);
        using var delete = await UnpinAsync(organizationId, messageId, Bob);

        put.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        delete.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(put)).Should().Be("permissions.forbidden");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE conversation_id = $1", channelId)).Should().Equal(1L);
    }

    [Fact]
    public async Task Put_WhenTheCellHasNoConfirmedEpoch_IsServiceUnavailableAndStoresNothingAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "hello");
        CellEpoch.Epoch = null;

        using var put = await PinAsync(organizationId, messageId, Alice);
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/pins", Alice);

        put.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        list.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(0L);
    }

    [Fact]
    public async Task Put_WhenTheConversationHasOneHundredPins_IsConflictUntilOneIsRemovedAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var first = await SendAsync(organizationId, channelId, "first");
        await SeedMessagesAndPinsAsync(organizationId, channelId, 99);

        using (await PinAsync(organizationId, first, Alice))
        {
        }

        var one = await SendAsync(organizationId, channelId, "one too many");
        using var refused = await PinAsync(organizationId, one, Alice);
        using (await UnpinAsync(organizationId, first, Alice))
        {
        }

        using var accepted = await PinAsync(organizationId, one, Alice);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(refused)).Should().Be("messaging.pin_limit");
        accepted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE conversation_id = $1", channelId)).Should().Equal(100L);
    }

    [Fact]
    public async Task Put_ConcurrentPinsAtTheLimit_NeverExceedItAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await SeedMessagesAndPinsAsync(organizationId, channelId, 98);
        var candidates = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            candidates.Add(await SendAsync(organizationId, channelId, $"candidate {index}"));
        }

        var responses = await Task.WhenAll(candidates.Select(id => PinAsync(organizationId, id, Alice)));

        try
        {
            responses.Count(response => response.StatusCode == HttpStatusCode.NoContent).Should().Be(2);
            responses.Count(response => response.StatusCode == HttpStatusCode.Conflict).Should().Be(3);
            (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE conversation_id = $1", channelId)).Should().Equal(100L);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task Put_MoreThanThirtyTimesAMinute_IsRateLimitedAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "hello");
        for (var index = 0; index < 30; index++)
        {
            using var response = await PinAsync(organizationId, messageId, Alice);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using var limited = await PinAsync(organizationId, messageId, Alice);

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await ErrorCodeAsync(limited)).Should().Be("messaging.rate_limited");
    }

    [Fact]
    public async Task Changes_AfterAPin_ReturnTheMessageAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "hello");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        var page = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages?epoch={s_epoch}&changed_after=1", Alice);

        var item = page["items"]!.AsArray().Should().ContainSingle().Which!;
        item["id"]!.GetValue<Guid>().Should().Be(messageId);
        item["versionSeq"]!.GetValue<long>().Should().Be(2);
    }

    [Fact]
    public async Task List_PinsNewestFirst_PagesByAKeysetCursorAndCarriesTheMessageShapeAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var ids = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            var id = await SendAsync(organizationId, channelId, $"message {index}");
            ids.Add(id);
            using var response = await PinAsync(organizationId, id, Alice);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        await SendAsync(organizationId, channelId, "not pinned");
        var path = $"/api/v1/orgs/{organizationId}/conversations/{channelId}/pins";
        var first = await GetJsonAsync($"{path}?limit=2", Alice);
        var second = await GetJsonAsync($"{path}?limit=2&after={Uri.EscapeDataString(first["next"]!.GetValue<string>())}", Alice);
        var third = await GetJsonAsync($"{path}?limit=2&after={Uri.EscapeDataString(second["next"]!.GetValue<string>())}", Alice);

        IdsOf(first).Should().Equal(ids[4], ids[3]);
        IdsOf(second).Should().Equal(ids[2], ids[1]);
        IdsOf(third).Should().Equal(ids[0]);
        third["next"].Should().BeNull();
        first["epoch"]!.GetValue<string>().Should().Be(s_epoch);
        var item = first["items"]![0]!;
        (item["text"]!.GetValue<string>(), item["authorAccountId"]!.GetValue<Guid>(), item["seq"]!.GetValue<long>()).Should().Be(("message 4", await AccountAsync(Alice), 9L));
        item["blocks"].Should().NotBeNull();
    }

    [Theory]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    public async Task List_WithAnInvalidLimit_IsBadRequestAsync(string query)
    {
        var (organizationId, channelId) = await ChannelAsync();

        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/pins?{query}", Alice);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.page_invalid");
    }

    [Fact]
    public async Task List_WithAMalformedCursor_IsBadRequestAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();

        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/pins?after=garbage", Alice);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.cursor_invalid");
    }

    [Fact]
    public async Task List_ForAnUnknownConversation_IsNotFoundAsync()
    {
        var (organizationId, _) = await ChannelAsync();

        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{Guid.CreateVersion7()}/pins", Alice);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(response)).Should().Be("messaging.conversation_not_found");
    }

    [Fact]
    public async Task List_ByAReaderOfAPublicChannelWhoIsNotAMember_ShowsThePinsAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var messageId = await SendAsync(organizationId, channelId, "hello");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        var page = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/pins", Bob);

        IdsOf(page).Should().Equal(messageId);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task PutDeleteAndList_ByAnAdminOutsideAPrivateChannel_AnswerLikeUnknownAndNeverShowThePinsAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Admin);
        var privateChannel = await CreatePrivateChannelAsync(organizationId, Alice, "Secret");
        var messageId = await SendAsync(organizationId, privateChannel, "private words");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using var put = await PinAsync(organizationId, messageId, Bob);
        using var delete = await UnpinAsync(organizationId, messageId, Bob);
        using var unknownMessage = await PinAsync(organizationId, Guid.CreateVersion7(), Bob);
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{privateChannel}/pins", Bob);
        using var unknownList = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{Guid.CreateVersion7()}/pins", Bob);

        foreach (var response in new[] { put, delete })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.message_not_found");
            (await response.Content.ReadAsStringAsync(CancellationToken)).Should().Be(await unknownMessage.Content.ReadAsStringAsync(CancellationToken), "no oracle for the message's existence");
        }

        list.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await list.Content.ReadAsStringAsync(CancellationToken)).Should().Be(await unknownList.Content.ReadAsStringAsync(CancellationToken));
        (await list.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("private words");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(1L);
        Publisher.Pins.Should().HaveCount(1);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task PutDeleteAndList_ByTheOrganizationOwnerOutsideAPrivateChannel_AreNotFoundAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var privateChannel = await CreatePrivateChannelAsync(organizationId, Bob, "Bob's secret");
        var messageId = await SendAsync(organizationId, privateChannel, "private words", Bob);
        using (await PinAsync(organizationId, messageId, Bob))
        {
        }

        using var put = await PinAsync(organizationId, messageId, Alice);
        using var delete = await UnpinAsync(organizationId, messageId, Alice);
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{privateChannel}/pins", Alice);

        put.StatusCode.Should().Be(HttpStatusCode.NotFound);
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        list.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(put)).Should().Be("messaging.message_not_found");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(1L);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task PutDeleteAndList_ByAMemberWhoLeftAPrivateChannel_AreNotFoundAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var privateChannel = await CreatePrivateChannelAsync(organizationId, Alice, "Secret", await AccountAsync(Bob));
        var messageId = await SendAsync(organizationId, privateChannel, "private words");
        using (await PinAsync(organizationId, messageId, Bob))
        {
        }

        using (await SendAsync(HttpMethod.Post, $"/api/v1/orgs/{organizationId}/conversations/{privateChannel}/leave", Bob, null))
        {
        }

        using var put = await PinAsync(organizationId, messageId, Bob);
        using var delete = await UnpinAsync(organizationId, messageId, Bob);
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{privateChannel}/pins", Bob);

        put.StatusCode.Should().Be(HttpStatusCode.NotFound);
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        list.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(1L);
    }

    [Theory]
    [InlineData("dm")]
    [InlineData("group_dm")]
    [Trait("Category", "Privacy")]
    public async Task PutDeleteAndList_ByANonParticipantOfADirectConversation_AnswerLikeUnknownAndNeverShowThePinsAsync(string kind)
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Admin);
        var alice = await AccountAsync(Alice);
        var other = await AddSilentMemberAsync(organizationId);
        var conversationId = Guid.CreateVersion7();
        await ExecuteAsync(
            "INSERT INTO messaging.conversations (id, org_id, kind, created_by, created_at, member_count) VALUES ($1, $2, $3, $4, now(), 2)",
            conversationId, organizationId, kind, alice);
        foreach (var member in new[] { alice, other })
        {
            await ExecuteAsync(
                "INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by) VALUES ($1, $2, $3, 'member', now(), 0, $4)",
                organizationId, conversationId, member, alice);
        }

        var messageId = await SendAsync(organizationId, conversationId, "between us");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using var put = await PinAsync(organizationId, messageId, Bob);
        using var delete = await UnpinAsync(organizationId, messageId, Bob);
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/pins", Bob);
        using var ownList = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/pins", Alice);

        put.StatusCode.Should().Be(HttpStatusCode.NotFound);
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        list.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await list.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("between us");
        ownList.StatusCode.Should().Be(HttpStatusCode.OK, "a participant reads the pins");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(1L);
    }


    private static Guid[] IdsOf(JsonNode page) => [.. page["items"]!.AsArray().Select(item => item!["id"]!.GetValue<Guid>())];

    private async Task<Guid> SendAsync(Guid organizationId, Guid channelId, string text, string author = Alice) =>
        (await SendMessageAsync(organizationId, channelId, author, text))["id"]!.GetValue<Guid>();

    private Task<HttpResponseMessage> PinAsync(Guid organizationId, Guid messageId, string username) =>
        SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{messageId}/pin", username, null);

    private Task<HttpResponseMessage> UnpinAsync(Guid organizationId, Guid messageId, string username) =>
        SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}/pin", username, null);

    private async Task<JsonNode> GetJsonAsync(string path, string username)
    {
        using var response = await GetAsync(path, username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    /// <summary>Messages by the owner with pins on them, written straight to the tables (the limit tests need 100 pins without 100 rate limited requests).</summary>
    private async Task SeedMessagesAndPinsAsync(Guid organizationId, Guid channelId, int count)
    {
        var alice = await AccountAsync(Alice);
        for (var index = 0; index < count; index++)
        {
            var id = Guid.CreateVersion7();
            await ExecuteAsync(
                """
                WITH change AS (UPDATE messaging.conversations SET change_seq = change_seq + 1, last_message_seq = change_seq + 1 WHERE id = $2 RETURNING change_seq),
                     message AS (
                        INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
                        SELECT $1, $3, $2, change_seq, change_seq, $4, $5, 'seeded', '[{"type":"paragraph","content":[{"type":"text","text":"seeded"}]}]'::jsonb, now() FROM change
                        RETURNING id)
                INSERT INTO messaging.pins (org_id, conversation_id, message_id, pinned_by, pinned_at)
                SELECT $3, $2, id, $4, now() - make_interval(secs => $6) FROM message
                """,
                id, channelId, organizationId, alice, Guid.NewGuid(), (double)(count - index + 1000));
        }
    }

    private async Task<(Guid OrganizationId, Guid ChannelId)> ChannelAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        return (organizationId, await CreateChannelAsync(organizationId, Alice, "General"));
    }
}
