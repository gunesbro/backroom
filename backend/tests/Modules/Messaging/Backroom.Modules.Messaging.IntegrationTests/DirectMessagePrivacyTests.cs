using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The privacy rules of DMs and group DMs (docs/contracts/phase-2.md, "Privacy rules and their tests": "No role reads others' messages", "Admin view
/// of private channels", "Private names and content stay with members"): Owner and Admin without a membership get the answer of a conversation that
/// does not exist on every route, DMs are not counted among the private channels, nobody outside the conversation is told anything live, and the
/// outbox holds ids only. Every flag that adds a route on a conversation is on, so the walk covers them all.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class DirectMessagePrivacyTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private const string Party = "%F0%9F%8E%89";
    private const string Secret = "Moonshot Reorganization";

    protected override bool DirectMessagesEnabled => true;

    protected override bool ReadStateEnabled => true;

    protected override bool ThreadsEnabled => true;

    protected override bool MessageEditEnabled => true;

    protected override bool MessageReactionsEnabled => true;

    protected override bool MessagePinsEnabled => true;

    [Theory]
    [InlineData("dm", SystemRoles.Owner)]
    [InlineData("dm", SystemRoles.Admin)]
    [InlineData("group_dm", SystemRoles.Owner)]
    [InlineData("group_dm", SystemRoles.Admin)]
    public async Task DirectConversation_ForOwnerAndAdminWithoutMembership_IsNotFoundOnEveryRouteAsync(string kind, string outsiderRole)
    {
        // Alice provisions the organization, so she holds the Owner role; Bob gets the role under test or creates.
        var organizationId = await ProvisionForAsync(Alice);
        var (creator, outsider) = outsiderRole == SystemRoles.Owner ? (Bob, Alice) : (Alice, Bob);
        await AddMemberAsync(organizationId, Bob, outsiderRole == SystemRoles.Owner ? SystemRoles.Member : SystemRoles.Admin);
        var creatorId = await AccountAsync(creator);
        var outsiderId = await AccountAsync(outsider);
        var others = new List<Guid> { await AddSilentMemberAsync(organizationId) };
        if (kind == "group_dm")
        {
            others.Add(await AddSilentMemberAsync(organizationId));
        }

        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", creator, new { accountIds = others });
        opened.StatusCode.Should().Be(HttpStatusCode.Created);
        var conversationId = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        var messageId = (await SendMessageAsync(organizationId, conversationId, creator, Secret))["id"]!.GetValue<Guid>();
        using var reply = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages/{messageId}/replies", creator, new { clientMessageId = Guid.NewGuid(), text = "a reply" });
        reply.EnsureSuccessStatusCode();
        var threadId = (await ReadJsonAsync(reply))["threadId"]!.GetValue<Guid>();

        var events = Publisher.Memberships.Count;
        var updates = Publisher.Conversations.Count;
        var unknown = Guid.CreateVersion7();
        var unknownMessage = Guid.CreateVersion7();
        var unknownThread = Guid.CreateVersion7();
        var before = await StateAsync(conversationId);

        (HttpMethod Method, string Path, object? Body)[] Routes(Guid id, Guid message, Guid thread) =>
        [
            (HttpMethod.Get, $"conversations/{id}", null),
            (HttpMethod.Patch, $"conversations/{id}", new { name = "Taken over", description = "x" }),
            (HttpMethod.Post, $"conversations/{id}/archive", null),
            (HttpMethod.Post, $"conversations/{id}/unarchive", null),
            (HttpMethod.Post, $"conversations/{id}/join", null),
            (HttpMethod.Post, $"conversations/{id}/leave", null),
            (HttpMethod.Get, $"conversations/{id}/members", null),
            (HttpMethod.Post, $"conversations/{id}/members", new { accountIds = new[] { outsiderId } }),
            (HttpMethod.Delete, $"conversations/{id}/members/{creatorId}", null),
            (HttpMethod.Delete, $"conversations/{id}/members/{outsiderId}", null),
            (HttpMethod.Put, $"conversations/{id}/owner", new { accountId = outsiderId }),
            (HttpMethod.Post, $"conversations/{id}/convert-to-private-channel", new { name = "Taken over" }),
            (HttpMethod.Get, $"conversations/{id}/messages", null),
            (HttpMethod.Post, $"conversations/{id}/messages", new { clientMessageId = Guid.NewGuid(), text = "let me in" }),
            (HttpMethod.Get, $"conversations/{id}/pins", null),
            (HttpMethod.Put, $"conversations/{id}/read-state", new { epoch = "7", lastReadSeq = 1, version = 0, mode = "auto" }),
            (HttpMethod.Post, $"conversations/{id}/messages/{message}/replies", new { clientMessageId = Guid.NewGuid(), text = "let me in" }),
            (HttpMethod.Patch, $"messages/{message}", new { blocks = JsonNode.Parse("""[{"type":"paragraph","children":[{"type":"text","text":"edited"}]}]""") }),
            (HttpMethod.Delete, $"messages/{message}", null),
            (HttpMethod.Put, $"messages/{message}/reactions/{Party}", null),
            (HttpMethod.Delete, $"messages/{message}/reactions/{Party}", null),
            (HttpMethod.Put, $"messages/{message}/pin", null),
            (HttpMethod.Delete, $"messages/{message}/pin", null),
            (HttpMethod.Get, $"messages/{message}/seen", null),
            (HttpMethod.Put, $"threads/{thread}/follow", null),
            (HttpMethod.Delete, $"threads/{thread}/follow", null),
        ];

        foreach (var ((method, path, body), (_, unknownPath, unknownBody)) in Routes(conversationId, messageId, threadId).Zip(Routes(unknown, unknownMessage, unknownThread)))
        {
            using var response = await SendAsync(method, $"/api/v1/orgs/{organizationId}/{path}", outsider, body);
            using var missing = await SendAsync(method, $"/api/v1/orgs/{organizationId}/{unknownPath}", outsider, unknownBody);

            response.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{method} {path}");
            var answer = await ReadJsonAsync(response);
            var answerToUnknown = await ReadJsonAsync(missing);
            answer.ToJsonString().Should().NotContain(Secret);
            // The trace id differs per request; everything else is the same.
            answer.AsObject().Remove("traceId");
            answerToUnknown.AsObject().Remove("traceId");
            Normalize(answer, (conversationId, unknown), (messageId, unknownMessage), (threadId, unknownThread))
                .Should().Be(Normalize(answerToUnknown, (conversationId, unknown), (messageId, unknownMessage), (threadId, unknownThread)),
                    $"{method} {path}: a {kind} answers exactly like something that does not exist");
        }

        using var conversations = await GetAsync($"/api/v1/orgs/{organizationId}/conversations", outsider);
        using var archived = await GetAsync($"/api/v1/orgs/{organizationId}/conversations?archived=true", outsider);
        using var channels = await GetAsync($"/api/v1/orgs/{organizationId}/channels", outsider);
        using var followed = await GetAsync($"/api/v1/orgs/{organizationId}/threads", outsider);
        foreach (var listing in new[] { conversations, archived, channels, followed })
        {
            var text = await listing.Content.ReadAsStringAsync(CancellationToken);
            text.Should().NotContain(conversationId.ToString()).And.NotContain(threadId.ToString()).And.NotContain(Secret);
        }

        (await StateAsync(conversationId)).Should().Equal(before, "nothing an outsider sends changes the conversation");
        Publisher.Memberships.Should().HaveCount(events);
        Publisher.Conversations.Should().HaveCount(updates);
        Publisher.Channels.Should().BeEmpty();
        Publisher.Memberships.Should().OnlyContain(payload => payload.AccountId != outsiderId, "nobody outside the conversation is told anything");

        var canRead = true;
        await InOrganizationAsync(organizationId, async services =>
            canRead = await services.GetRequiredService<IConversationReadAccess>().CanReadAsync(organizationId, conversationId, outsiderId, CancellationToken));
        canRead.Should().BeFalse("files, live subscriptions and notifications ask this");
    }

    [Fact]
    public async Task PrivateChannelCount_WithDmsAndGroupDms_CountsNoneOfThemUntilOneIsConvertedAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Admin);
        var carol = await AddSilentMemberAsync(organizationId);
        var bob = await AccountAsync(Bob);
        using var dm = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { carol } });
        using var group = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { bob, carol } });
        var groupId = (await ReadJsonAsync(group))["id"]!.GetValue<Guid>();

        var beforeConversion = await CountAsync(organizationId);
        using var converted = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{groupId}/convert-to-private-channel", Alice, new { name = Secret });
        var afterConversion = await CountAsync(organizationId);

        dm.StatusCode.Should().Be(HttpStatusCode.Created);
        converted.StatusCode.Should().Be(HttpStatusCode.OK);
        beforeConversion.Should().Be(0);
        afterConversion.Should().Be(1, "a converted group is a private channel and counts as one");
        using var count = await GetAsync($"/api/v1/orgs/{organizationId}/private-channels/count", Bob);
        (await ReadJsonAsync(count)).AsObject().Select(property => property.Key).Should().Equal(["count"], "a number and nothing else");
    }

    [Fact]
    public async Task OpenAndConvert_TellNobodyOutsideAndWriteNoNamesAnywhereAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        var outsider = await AddSilentMemberAsync(organizationId);

        using var dm = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { carol } });
        using var group = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { bob, carol } });
        var groupId = (await ReadJsonAsync(group))["id"]!.GetValue<Guid>();
        using var converted = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{groupId}/convert-to-private-channel", Bob, new { name = Secret });
        converted.StatusCode.Should().Be(HttpStatusCode.OK);

        var participants = new HashSet<Guid> { alice, bob, carol };
        Publisher.Channels.Should().BeEmpty("no DM and no converted group reaches the organization's group");
        Publisher.Memberships.Should().OnlyContain(payload => participants.Contains(payload.AccountId) && payload.AccountId != outsider);
        Publisher.Memberships.Should().HaveCount(5, "two for the DM and three for the group, each to the person's own account group");
        Publisher.Conversations.Should().ContainSingle().Which.ConversationId.Should().Be(groupId, "only the conversation's own group hears of the conversion");
        var outbox = await OutboxAsync(organizationId);
        outbox.Select(entry => entry.Payload.ToJsonString()).Should().NotContain(text => text.Contains(Secret, StringComparison.Ordinal), "ids only, never a name");
        outbox.Should().OnlyContain(entry => !entry.Payload.AsObject().ContainsKey("name") && !entry.Payload.AsObject().ContainsKey("text"));
        Logs.Entries.Should().NotContain(entry => entry.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Open_ByAnOutsideOwner_NeverRevealsAnExistingConversationOfOthersAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        using var theirs = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Bob, new { accountIds = new[] { carol } });
        var theirId = (await ReadJsonAsync(theirs))["id"]!.GetValue<Guid>();

        // The owner names the same other person: that is the owner's own DM, a different pair, never Bob's.
        using var mine = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { carol } });
        // The owner names both of Bob's people: the pair key includes the caller, so Bob's conversation cannot be found this way.
        using var both = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { bob, carol } });

        mine.StatusCode.Should().Be(HttpStatusCode.Created);
        both.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadJsonAsync(mine))["id"]!.GetValue<Guid>().Should().NotBe(theirId);
        (await ReadJsonAsync(both))["id"]!.GetValue<Guid>().Should().NotBe(theirId);
    }

    private async Task<int> CountAsync(Guid organizationId)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/private-channels/count", Alice);
        return (await ReadJsonAsync(response))["count"]!.GetValue<int>();
    }

    private async Task<object?[]> StateAsync(Guid conversationId) => await QuerySingleAsync(
        """
        SELECT c.kind, c.member_count, c.change_seq, c.archived_at IS NULL, c.pair_key IS NOT NULL, c.owner_account_id IS NULL,
            (SELECT count(*) FROM messaging.messages m WHERE m.conversation_id = c.id),
            (SELECT count(*) FROM messaging.reactions r JOIN messaging.messages m ON m.id = r.message_id WHERE m.conversation_id = c.id),
            (SELECT count(*) FROM messaging.pins p WHERE p.conversation_id = c.id),
            (SELECT count(*) FROM messaging.conversation_members cm WHERE cm.conversation_id = c.id AND cm.left_at IS NULL)
        FROM messaging.conversations c WHERE c.id = $1
        """,
        conversationId);

    private static string Normalize(JsonNode answer, params (Guid Real, Guid Unknown)[] ids)
    {
        var text = answer.ToJsonString();
        foreach (var (real, unknown) in ids)
        {
            text = text.Replace(real.ToString(), "{id}", StringComparison.Ordinal).Replace(unknown.ToString(), "{id}", StringComparison.Ordinal);
        }

        return text;
    }
}
