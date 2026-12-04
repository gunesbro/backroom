using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Forwarding;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>Forwarding never lets someone who cannot read a message learn it exists, read it or find where it lives (docs/contracts/phase-2.md, "Server details (step 16)").</summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class ForwardPrivacyTests(PostgresDatabase database, KeycloakRealm keycloak) : ForwardingTestBase(database, keycloak)
{
    [Fact]
    public async Task Forward_OfAMessageInAPrivateChannelByAnOwnerOutsideIt_IsTheSameNotFoundAsAnUnknownMessageAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var open = await CreateChannelAsync(organizationId, Alice, "Open");
        var secret = await CreatePrivateChannelAsync(organizationId, Bob, "secret");
        var original = (await SendMessageAsync(organizationId, secret, Bob, "hidden"))["id"]!.GetValue<Guid>();

        using var owner = await ForwardAsync(organizationId, original, Alice, [new { conversationId = open }]);
        using var unknown = await ForwardAsync(organizationId, Guid.CreateVersion7(), Alice, [new { conversationId = open }]);

        owner.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ProblemAsync(owner)).Should().Be(await ProblemAsync(unknown));
        (await CopyCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Forward_OfAMessageInAPrivateChannelByAnAdminOutsideIt_IsTheSameNotFoundAsAnUnknownMessageAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "admin");
        var open = await CreateChannelAsync(organizationId, Alice, "Open");
        var secret = await CreatePrivateChannelAsync(organizationId, Alice, "secret");
        var original = (await SendMessageAsync(organizationId, secret, Alice, "hidden"))["id"]!.GetValue<Guid>();

        using var admin = await ForwardAsync(organizationId, original, Bob, [new { conversationId = open }]);
        using var unknown = await ForwardAsync(organizationId, Guid.CreateVersion7(), Bob, [new { conversationId = open }]);

        admin.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ProblemAsync(admin)).Should().Be(await ProblemAsync(unknown));
        (await CopyCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Forward_OfAMessageInADirectMessageByAnOutsider_IsTheSameNotFoundAsAnUnknownMessageAsync()
    {
        var (organizationId, general, _, alice, _) = await TwoChannelsAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { carol } });
        var dm = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        var original = (await SendMessageAsync(organizationId, dm, Alice, "between us"))["id"]!.GetValue<Guid>();

        using var outsider = await ForwardAsync(organizationId, original, Bob, [new { conversationId = general }]);
        using var unknown = await ForwardAsync(organizationId, Guid.CreateVersion7(), Bob, [new { conversationId = general }]);

        outsider.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ProblemAsync(outsider)).Should().Be(await ProblemAsync(unknown));
        (await CopyCountAsync(organizationId)).Should().Be(0);
        alice.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Forward_ToATargetTheCallerCannotPostInOrCannotSeeOrDoesNotKnow_IsOneAnswerWithTheIndexAndStoresNothingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var open = await CreateChannelAsync(organizationId, Alice, "Open");
        var notJoined = await CreateChannelAsync(organizationId, Alice, "Not joined");
        var secret = await CreatePrivateChannelAsync(organizationId, Alice, "secret");
        using (var joined = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{open}/join", Bob, new { }))
        {
            joined.EnsureSuccessStatusCode();
        }

        var original = (await SendMessageAsync(organizationId, open, Alice, "x"))["id"]!.GetValue<Guid>();
        var answers = new List<string>();
        foreach (var target in new[] { notJoined, secret, Guid.CreateVersion7() })
        {
            using var response = await ForwardAsync(organizationId, original, Bob, [new { conversationId = open }, new { conversationId = target }]);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            answers.Add(await ProblemAsync(response));
        }

        answers.Distinct().Should().ContainSingle("a target that cannot be posted to, one that cannot be seen and one that does not exist look the same");
        answers[0].Should().Contain("\"target\":1");
        (await CopyCountAsync(organizationId)).Should().Be(0, "the first, valid target is not written either");
    }

    [Fact]
    public async Task Copy_OfAPrivateChannelMessage_ShowsTheKindOnlyAndALinkOnlyToReadersAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var open = await CreateChannelAsync(organizationId, Alice, "Open");
        using (var joined = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{open}/join", Bob, new { }))
        {
            joined.EnsureSuccessStatusCode();
        }

        var secret = await CreatePrivateChannelAsync(organizationId, Alice, "secret-name", bob);
        var original = (await SendMessageAsync(organizationId, secret, Alice, "inside"))["id"]!.GetValue<Guid>();
        var copy = (await ForwardToAsync(organizationId, original, Alice, open))[open];

        var asReader = (await MessageAsync(organizationId, open, copy, Bob))["forward"]!;
        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{secret}/members/{bob}", Alice))
        {
        }

        var asFormerMember = await MessageAsync(organizationId, open, copy, Bob);
        var forward = asFormerMember["forward"]!;

        asReader["originalMessageId"]!.GetValue<Guid>().Should().Be(original);
        asReader["source"]!["kind"]!.GetValue<string>().Should().Be("private_channel");
        asReader["source"]!["name"].Should().BeNull("a private channel's name never leaves it");
        forward["originalMessageId"].Should().BeNull();
        forward["originalConversationId"].Should().BeNull();
        forward["source"]!["kind"]!.GetValue<string>().Should().Be("private_channel");
        asFormerMember.ToJsonString().Should().NotContain("secret-name");
    }

    [Fact]
    public async Task Copy_OfAPublicChannelMessage_ShowsTheNameAndTheLinkAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "public words"))["id"]!.GetValue<Guid>();
        var copy = (await ForwardToAsync(organizationId, original, Alice, other))[other];

        var forward = (await MessageAsync(organizationId, other, copy, Bob))["forward"]!;

        forward["source"]!["kind"]!.GetValue<string>().Should().Be("public_channel");
        forward["source"]!["name"]!.GetValue<string>().Should().Be("General");
        forward["originalMessageId"]!.GetValue<Guid>().Should().Be(original);
        forward["originalConversationId"]!.GetValue<Guid>().Should().Be(general);
    }

    [Fact]
    public async Task Copy_OfADirectMessage_NamesNoParticipantAndGivesNoLinkToANonMemberAsync()
    {
        var (organizationId, general, _, alice, _) = await TwoChannelsAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { carol } });
        var dm = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        var original = (await SendMessageAsync(organizationId, dm, Alice, "private talk"))["id"]!.GetValue<Guid>();
        var copy = (await ForwardToAsync(organizationId, original, Alice, general))[general];

        var forward = (await MessageAsync(organizationId, general, copy, Bob))["forward"]!;

        forward["source"]!["kind"]!.GetValue<string>().Should().Be("dm");
        forward["source"]!["name"].Should().BeNull();
        forward["originalMessageId"].Should().BeNull();
        forward["originalConversationId"].Should().BeNull();
        forward.ToJsonString().Should().NotContain(carol.ToString());
        forward["authorAccountId"]!.GetValue<Guid>().Should().Be(alice, "the content stays visible to everyone who reads the copy; only the way back is closed");
    }

    [Fact]
    public async Task Forward_OfACopyWhoseOriginalTheCallerCannotRead_IsNotFoundAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var open = await CreateChannelAsync(organizationId, Alice, "Open");
        var third = await CreateChannelAsync(organizationId, Alice, "Third");
        using (var joined = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{open}/join", Bob, new { }))
        {
            joined.EnsureSuccessStatusCode();
        }

        var secret = await CreatePrivateChannelAsync(organizationId, Alice, "secret");
        var original = (await SendMessageAsync(organizationId, secret, Alice, "inside"))["id"]!.GetValue<Guid>();
        var copy = (await ForwardToAsync(organizationId, original, Alice, open))[open];

        using var response = await ForwardAsync(organizationId, copy, Bob, [new { conversationId = third }]);
        using var unknown = await ForwardAsync(organizationId, Guid.CreateVersion7(), Bob, [new { conversationId = third }]);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ProblemAsync(response)).Should().Be(await ProblemAsync(unknown));
        (await CopyCountAsync(organizationId)).Should().Be(1, "only Alice's copy exists");
    }

    [Fact]
    public async Task LiveMessage_OfACopy_CarriesALinkOnlyForAPublicSourceAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var open = await CreateChannelAsync(organizationId, Alice, "Open");
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        var secret = await CreatePrivateChannelAsync(organizationId, Alice, "secret");
        var publicOriginal = (await SendMessageAsync(organizationId, open, Alice, "p"))["id"]!.GetValue<Guid>();
        var privateOriginal = (await SendMessageAsync(organizationId, secret, Alice, "s"))["id"]!.GetValue<Guid>();

        await ForwardToAsync(organizationId, publicOriginal, Alice, other);
        await ForwardToAsync(organizationId, privateOriginal, Alice, other);

        var live = Publisher.Messages.Where(message => message.Message.Forward is not null).Select(message => message.Message.Forward!).ToList();
        live.Should().HaveCount(2);
        var publicLive = live.Single(forward => forward.Source.Kind == "public_channel");
        publicLive.OriginalMessageId.Should().Be(publicOriginal);
        var privateLive = live.Single(forward => forward.Source.Kind == "private_channel");
        privateLive.OriginalMessageId.Should().BeNull();
        privateLive.OriginalConversationId.Should().BeNull();
        privateLive.Source.Name.Should().BeNull();
    }

    [Fact]
    public async Task LiveEdit_OfACopyOfAPrivateChannelMessage_CarriesNoLinkAndNoNameAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var open = await CreateChannelAsync(organizationId, Alice, "Open");
        var secret = await CreatePrivateChannelAsync(organizationId, Alice, "secret-name");
        var original = (await SendMessageAsync(organizationId, secret, Alice, "inside"))["id"]!.GetValue<Guid>();
        await ForwardToAsync(organizationId, original, Alice, open);
        using (var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{original}", Alice, new { blocks = NoteBlocks("edited inside") }))
        {
            edit.EnsureSuccessStatusCode();
        }

        await PumpAsync<MessageEdited, MessageEditedHandler>(organizationId);

        var forward = Publisher.Edited.Single(payload => payload.Forward is not null).Forward!;
        forward.Source.Kind.Should().Be("private_channel");
        forward.Source.Name.Should().BeNull();
        forward.OriginalMessageId.Should().BeNull();
        forward.OriginalConversationId.Should().BeNull();
        forward.ThreadId.Should().BeNull();
        forward.RootMessageId.Should().BeNull();
    }
}
