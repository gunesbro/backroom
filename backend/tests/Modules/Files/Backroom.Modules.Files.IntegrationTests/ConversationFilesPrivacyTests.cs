using System.Diagnostics;
using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Files.Application.Tabs;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>
/// The Files tab and the privacy rules (docs/contracts/phase-2.md, "Privacy rules and their tests"): it lists what a download would allow, never more. A private
/// conversation's files reach only its members, another organization's conversation is as unknown as an unknown one, a file of a deleted or plan-hidden message, a
/// deleted, rejected or scanning file and a forwarded copy's original never appear to people who may not see them, and no name reaches a log or a trace.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", Privacy)]
public sealed class ConversationFilesPrivacyTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : ConversationFilesTestBase(database, keycloak, storage, scanner)
{
    private const string SecretName = "layoff-plan-İzmir-7f3a.pdf";

    [Fact]
    public async Task List_ForAPrivateChannelTheCallerIsNotIn_AnswersLikeAConversationThatDoesNotExistAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddBobAsync(org);
        var channel = await CreatePrivateChannelAsync(org, Alice, "secret");
        await ShareAsync(org, channel, Alice, TestFiles.Pdf(), "application/pdf", SecretName);
        var unknown = Guid.NewGuid();

        using var refused = await FilesTabAsync(org, channel, Bob);
        using var missing = await FilesTabAsync(org, unknown, Bob);
        using var filtered = await FilesTabAsync(org, channel, Bob, "?kind=nonsense&sharedBy=x&before=garbage");

        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(refused)).Should().Be("files.conversation_not_found");
        var body = await ReadJsonAsync(refused);
        var missingBody = await ReadJsonAsync(missing);
        body.ToJsonString().Should().NotContain("layoff").And.NotContain("secret");
        body.AsObject().Remove("traceId");
        missingBody.AsObject().Remove("traceId");
        body.ToJsonString().Replace(channel.ToString(), "{id}", StringComparison.Ordinal).Should().Be(missingBody.ToJsonString().Replace(unknown.ToString(), "{id}", StringComparison.Ordinal));
        filtered.StatusCode.Should().Be(HttpStatusCode.NotFound, "an unreadable conversation answers the same whatever the filters or the cursor say");
    }

    [Fact]
    public async Task List_ForThePrivateChannelsThread_FollowsTheParentsAccessAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddBobAsync(org);
        var channel = await CreatePrivateChannelAsync(org, Alice, "secret");
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        using var reply = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages/{root}/replies", Alice,
            new { clientMessageId = Guid.NewGuid(), text = "re", attachments = new[] { file } });
        reply.EnsureSuccessStatusCode();
        var threadId = (await ReadJsonAsync(reply))["threadId"]!.GetValue<Guid>();

        using var outsider = await FilesTabAsync(org, threadId, Bob);
        using var outsiderParent = await FilesTabAsync(org, channel, Bob);

        outsider.StatusCode.Should().Be(HttpStatusCode.NotFound);
        outsiderParent.StatusCode.Should().Be(HttpStatusCode.NotFound);
        FileIds(await FilesPageAsync(org, channel, Alice)).Should().Equal(file);
    }

    [Fact]
    public async Task List_AfterTheCallerLeftAPrivateChannel_NoLongerShowsItsFilesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddBobAsync(org);
        var channel = await CreatePrivateChannelAsync(org, Alice, "secret", await AccountAsync(Bob));
        var (file, _) = await ShareAsync(org, channel, Alice);
        FileIds(await FilesPageAsync(org, channel, Bob)).Should().Equal(file);

        using (var left = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/leave", Bob, null))
        {
            left.EnsureSuccessStatusCode();
        }

        using var response = await FilesTabAsync(org, channel, Bob);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain(file.ToString());
    }

    [Fact]
    public async Task List_AcrossOrganizations_NeverShowsAnotherOrganizationsFilesAsync()
    {
        var first = await ProvisionForAsync(Alice);
        var firstChannel = await CreateChannelAsync(first, Alice);
        var (file, _) = await ShareAsync(first, firstChannel, Alice);
        var second = await ProvisionForAsync(Bob);

        using var inOwnOrganization = await FilesTabAsync(second, firstChannel, Bob);
        using var inForeignOrganization = await FilesTabAsync(first, firstChannel, Bob);
        using var anonymous = await FilesTabAsync(first, firstChannel, null);

        inOwnOrganization.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(inOwnOrganization)).Should().Be("files.conversation_not_found");
        inForeignOrganization.IsSuccessStatusCode.Should().BeFalse();
        (await inForeignOrganization.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain(file.ToString());
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task List_NeverShowsDeletedRejectedScanningOrDeletedMessagesFilesToAnyoneAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddBobAsync(org);
        var channel = await CreatePrivateChannelAsync(org, Alice, "secret", await AccountAsync(Bob));
        var (shown, _) = await ShareAsync(org, channel, Alice);
        var (deletedFile, _) = await ShareAsync(org, channel, Alice);
        var (messageFile, deletedMessage) = await ShareAsync(org, channel, Alice);
        var scanning = await StartAsync(org, channel, Alice, "scanning.png", TestFiles.Png().Length, "image/png");
        using (var put = await PutAsync(scanning, TestFiles.Png()))
        {
            put.EnsureSuccessStatusCode();
        }

        using (var completed = await CompleteAsync(org, scanning.FileId, Alice))
        {
            completed.EnsureSuccessStatusCode();
        }

        (await DeleteFileAsync(org, deletedFile, Alice)).Should().Be(HttpStatusCode.NoContent);
        using (var delete = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{deletedMessage}", Alice, null))
        {
            delete.EnsureSuccessStatusCode();
        }

        foreach (var user in new[] { Alice, Bob })
        {
            var page = await FilesPageAsync(org, channel, user);
            FileIds(page).Should().Equal([shown], user);
            page.ToJsonString().Should().NotContain(deletedFile.ToString()).And.NotContain(messageFile.ToString()).And.NotContain(scanning.FileId.ToString());
        }
    }

    [Fact]
    public async Task List_WhenThePlanHidesTheMessage_LeavesItsFileOutAndTheCopyAddsNothingAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddBobAsync(org);
        var source = await CreatePrivateChannelAsync(org, Alice, "source");
        var target = await CreateChannelAsync(org, Alice, "target");
        await JoinChannelAsync(org, target, Bob);
        var (hiddenFile, hiddenMessage) = await ShareAsync(org, source, Alice);
        var (visibleFile, _) = await ShareAsync(org, source, Alice);
        using (var forward = await PostAsync($"/api/v1/orgs/{org}/messages/{hiddenMessage}/forward", Alice,
            new { targets = new[] { new { conversationId = target } }, clientRequestId = Guid.NewGuid() }))
        {
            forward.EnsureSuccessStatusCode();
        }

        await SendOkAsync(org, target, Alice, "newest");
        await AgeAsync(hiddenMessage);
        Limits.Set(org, 14);

        var sourcePage = await FilesPageAsync(org, source, Alice);
        var targetPage = await FilesPageAsync(org, target, Bob);

        FileIds(sourcePage).Should().Equal(visibleFile);
        sourcePage.ToJsonString().Should().NotContain(hiddenFile.ToString());
        FileIds(targetPage).Should().BeEmpty("the copy of a hidden original shows no attachment, so the target's tab has none either");
        targetPage.ToJsonString().Should().NotContain(hiddenFile.ToString());
        using var asBob = await FilesTabAsync(org, source, Bob);
        asBob.StatusCode.Should().Be(HttpStatusCode.NotFound, "the copy never opens the original's conversation");

        Limits.Set(org, null);
        FileIds(await FilesPageAsync(org, source, Alice)).Should().Equal(visibleFile, hiddenFile);
    }

    [Fact]
    public async Task List_WhenOlderFilesAreHidden_NoCursorNamesOneNorRevealsItsKindOrSharerAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        await AddBobAsync(org, channel);
        var bob = await AccountAsync(Bob);
        var alice = await AccountAsync(Alice);
        var hidden = new List<Guid>();
        foreach (var (user, content, type, name) in new[]
        {
            (Bob, TestFiles.Pdf(), "application/pdf", "hidden-a.pdf"),
            (Alice, TestFiles.Png(), "image/png", "hidden-b.png"),
            (Bob, TestFiles.Text("a,b\n1,2"), "text/csv", "hidden-c.csv"),
        })
        {
            var (file, message) = await ShareAsync(org, channel, user, content, type, name);
            await AgeAsync(message);
            hidden.Add(file);
        }

        var visible = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            visible.Add((await ShareAsync(org, channel, i == 1 ? Bob : Alice)).FileId);
        }

        Limits.Set(org, 14);
        var floor = DateTimeOffset.UtcNow.AddDays(-14);
        foreach (var query in new[] { string.Empty, "&kind=document", "&kind=image", "&kind=spreadsheet", $"&sharedBy={bob}", $"&sharedBy={alice}", $"&kind=image&sharedBy={bob}" })
        {
            string? cursor = null;
            var pages = 0;
            do
            {
                var page = await FilesPageAsync(org, channel, Alice, "?limit=1" + query + (cursor is null ? string.Empty : $"&before={cursor}"));
                cursor = page["next"]?.GetValue<string>();
                if (cursor is not null)
                {
                    FileTabCursor.TryDecode(cursor, out var at, out var named).Should().BeTrue();
                    hidden.Should().NotContain(named, $"the cursor of '{query}' names only rows that were listed");
                    at.Should().BeAfter(floor, "the cursor's time is never one from before the plan's moment");
                }

                page.ToJsonString().Should().NotContain("hidden-");
                pages++;
            }
            while (cursor is not null && pages < 10);

            pages.Should().BeLessThan(10, query);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task List_ForADirectConversationAnOwnerOrAdminIsNotIn_AnswersNotFoundAsync(bool ownerIsOutsider)
    {
        // Alice provisions the organization, so she is its Owner; Bob is an Admin. The one who is not in the conversation is the outsider.
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Admin);
        var (creator, outsider) = ownerIsOutsider ? (Bob, Alice) : (Alice, Bob);
        var silent = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO organization.members (org_id, account_id, display_name, email, locale, status, version, joined_at)
            VALUES ($1, $2, 'Silent', $3, 'en-US', 'active', 1, now())
            """,
            org, silent, $"{silent:N}@example.test");
        using var opened = await PostAsync($"/api/v1/orgs/{org}/dms", creator, new { accountIds = new[] { silent } });
        opened.StatusCode.Should().Be(HttpStatusCode.Created);
        var dm = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        var (file, _) = await ShareAsync(org, dm, creator, TestFiles.Pdf(), "application/pdf", SecretName);

        FileIds(await FilesPageAsync(org, dm, creator)).Should().Equal([file], "a member of the direct conversation sees its files");
        using var refused = await FilesTabAsync(org, dm, outsider);
        refused.StatusCode.Should().Be(HttpStatusCode.NotFound, "no role, owner included, reads a direct conversation it is not in");
        (await ErrorCodeAsync(refused)).Should().Be("files.conversation_not_found");
        (await refused.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("layoff");
    }

    [Fact]
    public async Task List_WhenThePlanHidesAReply_LeavesItsFileAndItsThreadOutAndLiftingTheLimitBringsThemBackAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        using var reply = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages/{root}/replies", Alice,
            new { clientMessageId = Guid.NewGuid(), text = "re", attachments = new[] { file } });
        reply.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await ReadJsonAsync(reply);
        var replyMessage = body["message"]!["id"]!.GetValue<Guid>();
        var threadId = body["threadId"]!.GetValue<Guid>();
        var (visible, _) = await ShareAsync(org, channel, Alice);

        // Hidden for real (the reply and its file are older than the window), then hidden only for Messaging (the file still looks like a candidate).
        await AgeAsync(replyMessage);
        Limits.Set(org, 14);
        var asCandidate = await FilesPageAsync(org, channel, Alice);
        await ExecuteAsync("UPDATE files.files SET shared_at = now() WHERE id = $1", file);
        var asDropped = await FilesPageAsync(org, channel, Alice);

        foreach (var page in new[] { asCandidate, asDropped })
        {
            FileIds(page).Should().Equal(visible);
            page.ToJsonString().Should().NotContain(file.ToString()).And.NotContain(threadId.ToString()).And.NotContain(replyMessage.ToString()).And.NotContain(root.ToString());
        }

        Limits.Set(org, null);
        await ExecuteAsync("UPDATE files.files SET shared_at = now() - interval '30 days' WHERE id = $1", file);
        var lifted = (await FilesPageAsync(org, channel, Alice))["items"]!.AsArray();
        lifted.Select(item => item!["fileId"]!.GetValue<Guid>()).Should().Equal(visible, file);
        lifted[1]!["threadId"]!.GetValue<Guid>().Should().Be(threadId);
        lifted[1]!["rootMessageId"]!.GetValue<Guid>().Should().Be(root);
    }

    [Fact]
    public async Task List_ForAReplyInAPrivateChannel_RevealsItsThreadOnlyToMembersAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddBobAsync(org);
        var channel = await CreatePrivateChannelAsync(org, Alice, "secret");
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var file = await UploadAsync(org, channel, Alice, TestFiles.Pdf(), "application/pdf", SecretName);
        using var reply = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages/{root}/replies", Alice,
            new { clientMessageId = Guid.NewGuid(), text = "re", attachments = new[] { file } });
        reply.StatusCode.Should().Be(HttpStatusCode.Created);
        var threadId = (await ReadJsonAsync(reply))["threadId"]!.GetValue<Guid>();

        using var outsider = await FilesTabAsync(org, channel, Bob);
        var asMember = await FilesPageAsync(org, channel, Alice);

        outsider.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain(threadId.ToString()).And.NotContain(root.ToString()).And.NotContain("layoff");
        asMember["items"]![0]!["threadId"]!.GetValue<Guid>().Should().Be(threadId);
    }

    [Fact]
    public async Task List_WhenCalled_LogsAndTracesNoFileNameAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var (file, _) = await ShareAsync(org, channel, Alice, TestFiles.Pdf(), "application/pdf", SecretName);
        var tags = new List<string>();
        var storeTraces = new HashSet<ActivityTraceId>();
        var requestTraces = new HashSet<ActivityTraceId>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Npgsql" or "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                lock (tags)
                {
                    tags.AddRange(activity.Tags.Select(tag => tag.Value ?? string.Empty));
                    tags.Add(activity.DisplayName);
                    (activity.Source.Name == "Npgsql" ? storeTraces : requestTraces).Add(activity.TraceId);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var page = await FilesPageAsync(org, channel, Alice);

        page["items"]![0]!["name"]!.GetValue<string>().Should().Be(SecretName, "the name is the answer");
        lock (tags)
        {
            requestTraces.Should().NotBeEmpty("the request has a trace");
            storeTraces.Should().NotBeEmpty().And.BeSubsetOf(requestTraces, "the statements are spans of the request's trace");
            tags.Should().NotContain(tag => tag.Contains("layoff", StringComparison.Ordinal) || tag.Contains("7f3a", StringComparison.Ordinal));
        }

        Logs.Entries.Should().NotContain(entry => entry.Contains("layoff", StringComparison.Ordinal) || entry.Contains("7f3a", StringComparison.Ordinal));
        Logs.Entries.Should().Contain(entry => entry.Contains(channel.ToString(), StringComparison.Ordinal), "the module logs ids");
        file.Should().NotBeEmpty();
    }
}
