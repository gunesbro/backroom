using System.Net;
using AwesomeAssertions;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>With <c>Features:PlanLimits</c> off a stored quota is not enforced, but the counters are kept, so the flag can be turned on later (flow 12, "Server details (step 24)").</summary>
[Collection(CellCollection.Name)]
public sealed class FileQuotaFlagOffTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : AttachmentTestBase(database, keycloak, storage, scanner)
{
    [Fact]
    public async Task UploadStart_WithAStoredQuotaAndTheFlagOff_IsNotRefusedShowsNoUsageAndStillCountsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        await ExecuteAsync("UPDATE organization.organizations SET file_quota_bytes = 10 WHERE id = $1", org);

        using var response = await StartUploadAsync(org, Alice, new { conversationId = channel, name = "a.png", size = 5_000, contentType = "image/png" });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadJsonAsync(response)).AsObject().ContainsKey("usage").Should().BeFalse();
        (await ScalarAsync("SELECT reserved_bytes FROM files.org_usage WHERE org_id = $1", org)).Should().Be(5_000L);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        (await ScalarAsync("SELECT used_bytes FROM files.org_usage WHERE org_id = $1", org)).Should().Be(600L);
        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await ScalarAsync("SELECT used_bytes FROM files.org_usage WHERE org_id = $1", org)).Should().Be(0L);
    }
}
