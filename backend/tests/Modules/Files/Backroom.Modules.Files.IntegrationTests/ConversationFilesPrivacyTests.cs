using System.Diagnostics;
using System.Net;
using AwesomeAssertions;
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
