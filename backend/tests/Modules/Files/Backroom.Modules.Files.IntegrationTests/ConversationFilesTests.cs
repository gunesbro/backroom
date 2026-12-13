using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Files.Application.Tabs;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>The Files tab (docs/contracts/phase-2.md, flow 6 step 7 and "Server details (step 25, tabs)"): what it lists, the filters, the order and the paging.</summary>
[Collection(CellCollection.Name)]
public sealed class ConversationFilesTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : ConversationFilesTestBase(database, keycloak, storage, scanner)
{
    [Fact]
    public async Task List_ReturnsTheAttachedFilesNewestFirstWithTheShapeTheClientNeedsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        await AddBobAsync(org, channel);
        var (first, firstMessage) = await ShareAsync(org, channel, Alice, TestFiles.Pdf(), "application/pdf", "Plan ş.pdf");
        var (second, secondMessage) = await ShareAsync(org, channel, Bob, name: "photo.png");

        var page = await FilesPageAsync(org, channel, Bob);

        FileIds(page).Should().Equal(second, first);
        page["next"].Should().BeNull();
        var items = page["items"]!.AsArray();
        items[0]!.AsObject().Select(pair => pair.Key).Should().BeEquivalentTo("fileId", "name", "size", "kind", "hasThumbnail", "sharedBy", "messageId", "createdAt");
        items[0]!["name"]!.GetValue<string>().Should().Be("photo.png");
        items[0]!["kind"]!.GetValue<string>().Should().Be("image");
        items[0]!["size"]!.GetValue<long>().Should().Be(TestFiles.Png().Length);
        items[0]!["hasThumbnail"]!.GetValue<bool>().Should().BeFalse("thumbnails come with their worker step");
        items[0]!["sharedBy"]!.GetValue<Guid>().Should().Be(await AccountAsync(Bob));
        items[0]!["messageId"]!.GetValue<Guid>().Should().Be(secondMessage);
        items[1]!["name"]!.GetValue<string>().Should().Be("Plan ş.pdf");
        items[1]!["kind"]!.GetValue<string>().Should().Be("document");
        items[1]!["messageId"]!.GetValue<Guid>().Should().Be(firstMessage);
        items[0]!["createdAt"]!.GetValue<DateTimeOffset>().Should().BeAfter(items[1]!["createdAt"]!.GetValue<DateTimeOffset>());
    }

    [Fact]
    public async Task List_LeavesOutFilesThatAreNotAttachedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var (shown, _) = await ShareAsync(org, channel, Alice);
        // Ready but in no message yet.
        await UploadAsync(org, channel, Alice, TestFiles.Png());
        // Still scanning: completed, the scan has not run.
        var scanning = await StartAsync(org, channel, Alice, "scanning.png", TestFiles.Png().Length, "image/png");
        using (var put = await PutAsync(scanning, TestFiles.Png()))
        {
            put.EnsureSuccessStatusCode();
        }

        using (var completed = await CompleteAsync(org, scanning.FileId, Alice))
        {
            completed.EnsureSuccessStatusCode();
        }

        // Rejected by the scan.
        var infected = TestFiles.Text(ClamAvServer.Eicar);
        var rejected = await StartAsync(org, channel, Alice, "virus.txt", infected.Length, "text/plain");
        using (var put = await PutAsync(rejected, infected))
        {
            put.EnsureSuccessStatusCode();
        }

        using (var completed = await CompleteAsync(org, rejected.FileId, Alice))
        {
            completed.EnsureSuccessStatusCode();
        }

        await RunScanJobAsync();
        // Deleted by the uploader, and the file of a deleted message.
        var (deletedFile, _) = await ShareAsync(org, channel, Alice);
        (await DeleteFileAsync(org, deletedFile, Alice)).Should().Be(HttpStatusCode.NoContent);
        var (_, deletedMessage) = await ShareAsync(org, channel, Alice);
        using (var delete = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{deletedMessage}", Alice, null))
        {
            delete.EnsureSuccessStatusCode();
        }

        var page = await FilesPageAsync(org, channel, Alice);

        FileIds(page).Should().Equal(shown);
    }

    [Fact]
    public async Task List_WithAKindOrASharer_ReturnsOnlyThoseFilesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        await AddBobAsync(org, channel);
        var bob = await AccountAsync(Bob);
        var alice = await AccountAsync(Alice);
        var (pdf, _) = await ShareAsync(org, channel, Alice, TestFiles.Pdf(), "application/pdf", "a.pdf");
        var (csv, _) = await ShareAsync(org, channel, Bob, TestFiles.Text("a,b\n1,2"), "text/csv", "b.csv");
        var (image, _) = await ShareAsync(org, channel, Bob);
        var (otherImage, _) = await ShareAsync(org, channel, Alice);

        FileIds(await FilesPageAsync(org, channel, Alice, "?kind=image")).Should().Equal(otherImage, image);
        FileIds(await FilesPageAsync(org, channel, Alice, "?kind=document")).Should().Equal(pdf);
        FileIds(await FilesPageAsync(org, channel, Alice, "?kind=spreadsheet")).Should().Equal(csv);
        FileIds(await FilesPageAsync(org, channel, Alice, "?kind=archive")).Should().BeEmpty();
        FileIds(await FilesPageAsync(org, channel, Alice, $"?sharedBy={bob}")).Should().Equal(image, csv);
        FileIds(await FilesPageAsync(org, channel, Alice, $"?sharedBy={alice}")).Should().Equal(otherImage, pdf);
        FileIds(await FilesPageAsync(org, channel, Alice, $"?kind=image&sharedBy={bob}")).Should().Equal(image);
        FileIds(await FilesPageAsync(org, channel, Alice, $"?kind=document&sharedBy={bob}")).Should().BeEmpty();
        FileIds(await FilesPageAsync(org, channel, Alice, $"?sharedBy={Guid.NewGuid()}")).Should().BeEmpty("a person who shared nothing, or does not exist, has an empty list");
    }

    [Fact]
    public async Task List_WithInvalidParameters_AnswersBadRequestAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        await ShareAsync(org, channel, Alice);

        foreach (var (query, code) in new[]
        {
            ("?kind=Image", "files.kind_invalid"),
            ("?kind=video", "files.kind_invalid"),
            ("?kind=", "files.kind_invalid"),
            ("?kind=image%20", "files.kind_invalid"),
            ("?sharedBy=alice", "files.shared_by_invalid"),
            ("?sharedBy=", "files.shared_by_invalid"),
            ("?sharedBy=00000000-0000-0000-0000-000000000000", "files.shared_by_invalid"),
            ("?before=garbage", "files.cursor_invalid"),
            ("?before=", "files.cursor_invalid"),
            ("?before=AAAA", "files.cursor_invalid"),
            ("?limit=0", "files.page_invalid"),
            ("?limit=101", "files.page_invalid"),
            ("?limit=-5", "files.page_invalid"),
        })
        {
            using var response = await FilesTabAsync(org, channel, Alice, query);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, query);
            (await ErrorCodeAsync(response)).Should().Be(code, query);
        }
    }

    [Fact]
    public async Task List_WhenFilesShareTheirCreationTime_PagesWithoutGapsOrDuplicatesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var files = new List<Guid>();
        for (var i = 0; i < 7; i++)
        {
            files.Add((await ShareAsync(org, channel, Alice)).FileId);
        }

        // Two groups with one creation time each: the order inside a group comes from the id.
        var now = DateTimeOffset.UtcNow;
        await SetFileTimeAsync(now.AddMinutes(-1), [.. files.Take(4)]);
        await SetFileTimeAsync(now.AddMinutes(-2), [.. files.Skip(4)]);
        var all = FileIds(await FilesPageAsync(org, channel, Alice, "?limit=100"));
        all.Should().HaveCount(7).And.OnlyHaveUniqueItems();

        foreach (var size in new[] { 1, 2, 3, 4 })
        {
            var seen = new List<Guid>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var page = await FilesPageAsync(org, channel, Alice, $"?limit={size}" + (cursor is null ? string.Empty : $"&before={cursor}"));
                seen.AddRange(FileIds(page));
                cursor = page["next"]?.GetValue<string>();
                pages++;
            }
            while (cursor is not null && pages < 50);

            seen.Should().Equal(all, $"pages of {size} give the same sequence without gaps or repeats");
        }
    }

    [Fact]
    public async Task List_WithAFilter_KeepsPagingByTheFilteredRowsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var images = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            images.Add((await ShareAsync(org, channel, Alice)).FileId);
            await ShareAsync(org, channel, Alice, TestFiles.Pdf(), "application/pdf", $"d{i}.pdf");
        }

        var first = await FilesPageAsync(org, channel, Alice, "?kind=image&limit=2");
        var second = await FilesPageAsync(org, channel, Alice, $"?kind=image&limit=2&before={first["next"]!.GetValue<string>()}");
        var third = await FilesPageAsync(org, channel, Alice, $"?kind=image&limit=2&before={second["next"]!.GetValue<string>()}");

        FileIds(first).Concat(FileIds(second)).Concat(FileIds(third)).Should().Equal(Enumerable.Reverse(images));
        third["next"].Should().BeNull();
    }

    [Fact]
    public async Task List_ShowsTheFilesOfThreadRepliesInTheConversationTheyWereUploadedToAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        using var reply = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages/{root}/replies", Alice,
            new { clientMessageId = Guid.NewGuid(), text = "re", attachments = new[] { file } });
        reply.EnsureSuccessStatusCode();
        var threadId = (await ReadJsonAsync(reply))["threadId"]!.GetValue<Guid>();
        var threadFile = await UploadAsync(org, threadId, Alice, TestFiles.Png());
        using var second = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages/{root}/replies", Alice,
            new { clientMessageId = Guid.NewGuid(), text = "again", attachments = new[] { threadFile } });
        second.EnsureSuccessStatusCode();

        FileIds(await FilesPageAsync(org, channel, Alice)).Should().Equal(file);
        FileIds(await FilesPageAsync(org, threadId, Alice)).Should().Equal(threadFile);
    }

    [Fact]
    public async Task List_AfterAForward_ShowsTheOriginalsFileOnlyWhereItWasSharedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var target = await CreateChannelAsync(org, Alice, "elsewhere");
        var (file, message) = await ShareAsync(org, channel, Alice);
        using var forward = await PostAsync($"/api/v1/orgs/{org}/messages/{message}/forward", Alice,
            new { targets = new[] { new { conversationId = target } }, clientRequestId = Guid.NewGuid() });
        forward.EnsureSuccessStatusCode();

        FileIds(await FilesPageAsync(org, channel, Alice)).Should().Equal(file);
        FileIds(await FilesPageAsync(org, target, Alice)).Should().BeEmpty("a copy has no attachment row of its own, so it adds no file to the tab");
    }

    [Fact]
    public async Task List_WhenThePlanHidesMessagesAmongTheCandidates_KeepsEveryPageFullAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var shared = new List<(Guid File, Guid Message)>();
        for (var i = 0; i < 9; i++)
        {
            shared.Add(await ShareAsync(org, channel, Alice));
        }

        // The first three messages are the oldest and the plan hides them; their files are put among the others in the tab's order (newest first: 8, 0, 7, 6, 1, 5, 4, 2, 3),
        // so the tab has to look past them to fill a page.
        for (var hidden = 0; hidden < 3; hidden++)
        {
            await AgeAsync(shared[hidden].Message);
        }

        var now = DateTimeOffset.UtcNow;
        var order = new[] { 8, 0, 7, 6, 1, 5, 4, 2, 3 };
        for (var position = 0; position < order.Length; position++)
        {
            await SetFileTimeAsync(now.AddMinutes(-(position + 1)), shared[order[position]].File);
        }

        Limits.Set(org, 14);
        var expected = order.Where(index => index >= 3).Select(index => shared[index].File).ToArray();
        FileIds(await FilesPageAsync(org, channel, Alice, "?limit=100")).Should().Equal(expected);

        var sizes = new List<int>();
        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await FilesPageAsync(org, channel, Alice, "?limit=2" + (cursor is null ? string.Empty : $"&before={cursor}"));
            sizes.Add(page["items"]!.AsArray().Count);
            seen.AddRange(FileIds(page));
            cursor = page["next"]?.GetValue<string>();
        }
        while (cursor is not null && sizes.Count < 20);

        seen.Should().Equal(expected);
        sizes.Should().Equal([2, 2, 2], "every page is full although a third of the candidates are hidden, and the last one ends the list");
    }

    [Fact]
    public async Task List_WhenMoreCandidatesAreHiddenThanARequestLooksAt_ReturnsAShortPageWithACursorThatLosesNothingAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var hiddenShares = new List<(Guid File, Guid Message)>();
        for (var i = 0; i < 10; i++)
        {
            hiddenShares.Add(await ShareAsync(org, channel, Alice));
        }

        var (older, _) = await ShareAsync(org, channel, Alice);
        foreach (var share in hiddenShares)
        {
            await AgeAsync(share.Message);
        }

        // The statement never returns a file shared before the plan's moment, so this is a simulated disagreement between the two modules (a carrier hidden although its file is
        // newer than the moment): ten hidden candidates are newer than the one visible file, and with limit=1 a request reads at most 4 rounds of 2 candidates.
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < hiddenShares.Count; i++)
        {
            await SetFileTimeAsync(now.AddMinutes(-(i + 1)), hiddenShares[i].File);
        }

        await SetFileTimeAsync(now.AddMinutes(-30), older);
        Limits.Set(org, 14);

        var first = await FilesPageAsync(org, channel, Alice, "?limit=1");
        first["items"]!.AsArray().Should().BeEmpty("the request looked at eight hidden candidates and found nothing to show");
        first["next"].Should().NotBeNull("the walk is not over: nothing was shown, so the cursor is after the last candidate looked at (the eighth)");
        FileTabCursor.TryDecode(first["next"]!.GetValue<string>(), out _, out var firstCursorFile).Should().BeTrue();
        firstCursorFile.Should().Be(hiddenShares[7].File);

        var seen = new List<Guid>();
        string? cursor = first["next"]!.GetValue<string>();
        var pages = 1;
        while (cursor is not null && pages < 20)
        {
            var page = await FilesPageAsync(org, channel, Alice, $"?limit=1&before={cursor}");
            seen.AddRange(FileIds(page));
            cursor = page["next"]?.GetValue<string>();
            pages++;
        }

        seen.Should().Equal(older);
    }

    [Fact]
    public async Task List_WhenRoundsRunOutAfterARowWasShown_TheCursorNamesThatRowAndNeverADroppedOneAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        // The hidden messages are the first ones sent (the plan hides a prefix of the numbers); the two visible ones follow.
        var dropped = new List<(Guid File, Guid Message)>();
        for (var i = 0; i < 10; i++)
        {
            dropped.Add(await ShareAsync(org, channel, Alice));
        }

        var (oldest, _) = await ShareAsync(org, channel, Alice);
        var (newest, _) = await ShareAsync(org, channel, Alice);
        foreach (var share in dropped)
        {
            await AgeAsync(share.Message);
        }

        // A simulated disagreement between the modules, as in the test above: ten hidden candidates between two visible files, at times that keep them candidates.
        var now = DateTimeOffset.UtcNow;
        await SetFileTimeAsync(now.AddMinutes(-1), newest);
        for (var i = 0; i < dropped.Count; i++)
        {
            await SetFileTimeAsync(now.AddMinutes(-(i + 2)), dropped[i].File);
        }

        await SetFileTimeAsync(now.AddMinutes(-60), oldest);
        Limits.Set(org, 14);

        var first = await FilesPageAsync(org, channel, Alice, "?limit=1");
        FileIds(first).Should().Equal(newest);
        var next = first["next"]!.GetValue<string>();
        FileTabCursor.TryDecode(next, out _, out var named).Should().BeTrue();
        named.Should().Be(newest, "the cursor names the row that was shown, not one of the dropped candidates after it");

        var seen = new List<Guid>(FileIds(first));
        string? cursor = next;
        var pages = 1;
        while (cursor is not null && pages < 30)
        {
            var page = await FilesPageAsync(org, channel, Alice, $"?limit=1&before={cursor}");
            seen.AddRange(FileIds(page));
            cursor = page["next"]?.GetValue<string>();
            pages++;
        }

        seen.Should().Equal(newest, oldest);
    }

    [Fact]
    public async Task List_WhenAFileWasSharedBeforeThePlansMoment_IsNotEvenACandidateAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var (old, oldMessage) = await ShareAsync(org, channel, Alice);
        var (visible, _) = await ShareAsync(org, channel, Alice);
        await AgeAsync(oldMessage);
        await SetFileTimeAsync(DateTimeOffset.UtcNow.AddDays(-30), old);
        Limits.Set(org, 14);

        var page = await FilesPageAsync(org, channel, Alice);

        FileIds(page).Should().Equal(visible);
        page["next"].Should().BeNull();
    }
}

/// <summary>With <c>Features:Files</c> on and <c>Features:Attachments</c> off the Files tab is not available yet.</summary>
[Collection(CellCollection.Name)]
public sealed class ConversationFilesFlagTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : FilesTestBase(database, keycloak, storage, scanner)
{
    protected override IReadOnlyDictionary<string, string> CellConfiguration => new Dictionary<string, string> { ["Features:Files"] = "true" };

    [Fact]
    public async Task List_WithTheAttachmentsFlagOff_AnswersNotFoundBeforeLookingAtAnythingAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);

        foreach (var query in new[] { string.Empty, "?limit=0", "?kind=nonsense", "?before=garbage" })
        {
            using var response = await GetAsync($"/api/v1/orgs/{org}/conversations/{channel}/files{query}", Alice);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, query);
            (await ErrorCodeAsync(response)).Should().Be("files.attachments_unavailable", query);
        }
    }
}

/// <summary>With <c>Features:Files</c> on and <c>Features:Attachments</c> off, deleting a message still releases the files it carried (stored rows from an earlier run stay consistent).</summary>
[Collection(CellCollection.Name)]
public sealed class MessageDeleteWithAttachmentsOffTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : FilesTestBase(database, keycloak, storage, scanner)
{
    protected override IReadOnlyDictionary<string, string> CellConfiguration => new Dictionary<string, string> { ["Features:Files"] = "true", ["Features:MessageEdit"] = "true" };

    [Fact]
    public async Task DeleteMessage_WithTheAttachmentsFlagOff_StillReleasesItsAttachedFilesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var account = await AccountAsync(Alice);
        using var sent = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages", Alice, new { clientMessageId = Guid.NewGuid(), text = "with a file" });
        sent.EnsureSuccessStatusCode();
        var message = (await ReadJsonAsync(sent))["id"]!.GetValue<Guid>();
        var file = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO files.files (id, org_id, uploader_account_id, conversation_id, name, size, declared_type, detected_type, kind, storage_key, status, created_at, shared_at, ready_at, message_id, disposition_stored)
            VALUES ($1, $2, $3, $4, 'a.png', 1000, 'image/png', 'image/png', 'image', $2 || '/' || $1, 'attached', now(), now(), now(), $5, true)
            """,
            file, org, account, channel, message);
        await ExecuteAsync("INSERT INTO messaging.message_attachments (org_id, message_id, file_id, position) VALUES ($1, $2, $3, 1)", org, message, file);

        using var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{message}", Alice, null);

        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("deleted", "the tombstone erased the attachment rows, so the file must not stay attached");
    }
}
