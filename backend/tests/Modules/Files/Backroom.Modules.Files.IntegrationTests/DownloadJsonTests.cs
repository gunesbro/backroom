using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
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
        url.Query.Should().Contain("X-Amz-Signature=").And.Contain("response-content-disposition=attachment");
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
