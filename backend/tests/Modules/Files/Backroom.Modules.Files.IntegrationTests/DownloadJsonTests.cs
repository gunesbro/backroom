using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>The JSON form of a download, the <c>FileReady</c> notice and the development store's CORS (docs/contracts/phase-2.md, flow 6, "Server details (step 22)").</summary>
[Collection(CellCollection.Name)]
public sealed class DownloadJsonTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : FilesTestBase(database, keycloak, storage, scanner)
{
    private Task<HttpResponseMessage> JsonDownloadAsync(Guid organizationId, Guid fileId, string username) =>
        SendAsync(HttpMethod.Get, $"/api/v1/orgs/{organizationId}/files/{fileId}/download", username, null,
            request => request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json")));

    [Fact]
    public async Task Download_WithAcceptJson_AnswersTheSignedUrlWithoutARedirectAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var content = TestFiles.Png();
        var file = await UploadAsync(org, channel, Alice, content);

        using var response = await JsonDownloadAsync(org, file, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Location.Should().BeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.GetValues("Referrer-Policy").Should().Contain("no-referrer");
        var body = await ReadJsonAsync(response);
        var url = new Uri(body["url"]!.GetValue<string>());
        url.AbsolutePath.Should().Be($"/{Bucket}/{org}/{file}");
        url.Query.Should().Contain("X-Amz-Signature=").And.NotContain("response-content-disposition", "the object carries its own disposition");
        body["expiresAt"]!.GetValue<DateTimeOffset>().Should().BeCloseTo(DateTimeOffset.UtcNow.AddSeconds(60), TimeSpan.FromSeconds(10));
        using var fetched = await StorageClient.GetAsync(url, CancellationToken);
        (await fetched.Content.ReadAsByteArrayAsync(CancellationToken)).Should().Equal(content);
        Logs.Entries.Should().NotContain(entry => entry.Contains("X-Amz-Signature", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("application/json;q=0")]
    [InlineData("*/*")]
    [InlineData("text/html,application/json;q=0.0")]
    public async Task Download_WhenJsonIsNotAskedFor_StaysARedirectAsync(string accept)
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());

        using var response = await SendAsync(HttpMethod.Get, $"/api/v1/orgs/{org}/files/{file}/download", Alice, null,
            request => request.Headers.TryAddWithoutValidation("Accept", accept));

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Download_WithAcceptJsonAmongOthers_AnswersJsonAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());

        using var response = await SendAsync(HttpMethod.Get, $"/api/v1/orgs/{org}/files/{file}/download", Alice, null,
            request => request.Headers.TryAddWithoutValidation("Accept", "text/html, application/json;q=0.5"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Download_WithoutAcceptJson_StaysARedirectAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());

        using var response = await DownloadAsync(org, file, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Download_WithAcceptJson_RefusesLikeTheRedirectAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        await JoinChannelAsync(org, channel, Bob);
        var file = await UploadAsync(org, channel, Bob, TestFiles.Png());

        using var other = await JsonDownloadAsync(org, file, Alice);
        using var unknown = await JsonDownloadAsync(org, Guid.NewGuid(), Alice);

        other.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(other)).Should().Be("files.not_found");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Scan_WhenTheFileIsClean_TellsOnlyTheUploaderItIsReadyAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);

        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());

        var notice = Live.Ready.Should().ContainSingle().Which;
        notice.Should().Be(new Backroom.Modules.Realtime.Contracts.FileReadyPayload(org, await AccountAsync(Alice), file, "ready", "image"));
        Live.Rejected.Should().BeEmpty();
    }

    [Fact]
    public async Task Scan_WhenTheFileIsInfected_SendsNoReadyNoticeAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var content = TestFiles.Text(ClamAvServer.Eicar);
        var upload = await StartAsync(org, channel, Alice, "virus.txt", content.Length, "text/plain");
        using (var put = await PutAsync(upload, content))
        {
            put.EnsureSuccessStatusCode();
        }

        using var completed = await CompleteAsync(org, upload.FileId, Alice);
        completed.EnsureSuccessStatusCode();
        await RunScanJobAsync();

        Live.Rejected.Should().ContainSingle();
        Live.Ready.Should().BeEmpty();
    }

    [Fact]
    public async Task Upload_StoresTheDispositionWithTheNameAndTheStoreAnswersWithItAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        // The double space checks that signing, which collapses spaces, still accepts the header as sent.
        const string Name = "İstanbul  \"rapor\" 😀.pdf";
        var content = TestFiles.Pdf();
        var upload = await StartAsync(org, channel, Alice, Name, content.Length, "application/pdf");
        upload.Headers["Content-Disposition"].Should().Be(DownloadDisposition.For(Name));
        using (var put = await PutAsync(upload, content))
        {
            put.EnsureSuccessStatusCode();
        }

        using var completed = await CompleteAsync(org, upload.FileId, Alice);
        completed.EnsureSuccessStatusCode();
        await RunScanJobAsync();
        using var response = await JsonDownloadAsync(org, upload.FileId, Alice);
        var url = new Uri((await ReadJsonAsync(response))["url"]!.GetValue<string>());

        url.ToString().Should().NotContain("rapor").And.NotContain("stanbul").And.NotContain("filename");
        url.Query.Should().NotContain("response-content-disposition", "the object carries its own");
        using var fetched = await StorageClient.GetAsync(url, CancellationToken);
        fetched.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        fetched.Content.Headers.ContentDisposition.FileNameStar.Should().Be(Name);
        fetched.Content.Headers.ContentDisposition.FileName.Should().Be("Istanbul  _rapor_ _.pdf");
        fetched.Headers.TryGetValues("X-Content-Type-Options", out _).Should().BeFalse("the store's own headers are a deploy-phase matter");
    }

    [Fact]
    public async Task Upload_WithAMissingOrDifferentDisposition_IsRefusedByTheStoreAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var content = TestFiles.Pdf();
        var upload = await StartAsync(org, channel, Alice, "plan.pdf", content.Length, "application/pdf");

        var without = new Dictionary<string, string>(upload.Headers);
        without.Remove("Content-Disposition");
        var inline = new Dictionary<string, string>(upload.Headers) { ["Content-Disposition"] = "inline" };
        var otherName = new Dictionary<string, string>(upload.Headers) { ["Content-Disposition"] = DownloadDisposition.For("other.pdf") };

        foreach (var headers in new[] { without, inline, otherName })
        {
            using var refused = await PutAsync(upload, content, headers);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await Services.GetRequiredService<IFileStorageProvider>().ForOrganization(org).GetSizeAsync($"{org}/{upload.FileId}", CancellationToken)).Should().BeNull("no refused upload stored an object");
    }

    [Fact]
    public async Task Download_OfAFileStoredWithoutADisposition_IsStillAnAttachmentAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await ExecuteAsync("UPDATE files.files SET disposition_stored = false WHERE id = $1", file); // as a file from before the column

        using var response = await JsonDownloadAsync(org, file, Alice);
        var url = new Uri((await ReadJsonAsync(response))["url"]!.GetValue<string>());

        url.Query.Should().Contain("response-content-disposition=attachment");
        using var fetched = await StorageClient.GetAsync(url, CancellationToken);
        fetched.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
    }

    [Fact]
    public async Task ObjectStore_AllowsTheDispositionHeaderInAPreflightFromTheListedOriginsAsync()
    {
        var url = new Uri(Storage.Url, $"{Bucket}/some-key");
        foreach (var origin in SeaweedFsServer.AllowedOrigins)
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, url);
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", "PUT");
            request.Headers.Add("Access-Control-Request-Headers", "content-type,if-none-match,content-disposition");
            using var allowed = await StorageClient.SendAsync(request, CancellationToken);

            allowed.Headers.GetValues("Access-Control-Allow-Origin").Should().ContainSingle().Which.Should().Be(origin);
            allowed.Headers.GetValues("Access-Control-Allow-Headers").Single().ToLowerInvariant().Should().Match(headers => headers.Contains("content-disposition", StringComparison.Ordinal) || headers.Contains('*', StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ObjectStore_AnswersAPreflightOnlyForTheDevelopmentOriginsAsync()
    {
        var url = new Uri(Storage.Url, $"{Bucket}/some-key");
        foreach (var origin in SeaweedFsServer.AllowedOrigins)
        {
            using var allowed = await PreflightAsync(url, origin);
            allowed.Headers.TryGetValues("Access-Control-Allow-Origin", out var echoed).Should().BeTrue($"{origin} is a development origin");
            echoed!.Should().ContainSingle().Which.Should().Be(origin);
            allowed.Headers.GetValues("Access-Control-Allow-Methods").Single().Should().Contain("PUT");
        }

        using var refused = await PreflightAsync(url, "https://evil.example");
        refused.Headers.TryGetValues("Access-Control-Allow-Origin", out var other).Should().BeFalse("only the listed origins are allowed, never a wildcard");
        other.Should().BeNull();
    }

    private async Task<HttpResponseMessage> PreflightAsync(Uri url, string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Options, url);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "PUT");
        request.Headers.Add("Access-Control-Request-Headers", "content-type,if-none-match");
        return await StorageClient.SendAsync(request, CancellationToken);
    }
}
