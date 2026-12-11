using System.Diagnostics;
using AwesomeAssertions;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;
using Xunit.Sdk;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>A page of messages with files reads them in a fixed number of statements, however many messages carry files (no N+1).</summary>
[Collection(CellCollection.Name)]
public sealed class AttachmentPerformanceTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : AttachmentTestBase(database, keycloak, storage, scanner)
{
    [Fact]
    public async Task ListMessages_WithFilesOnEveryMessage_UsesTheSameNumberOfStatementsAsWithoutAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var plain = await CreateChannelAsync(org, Alice, "plain");
        var withFiles = await CreateChannelAsync(org, Alice, "files");
        var file = await UploadAsync(org, withFiles, Alice, TestFiles.Png());
        await SendOkAsync(org, withFiles, Alice, "m0", file);
        for (var i = 1; i < 25; i++)
        {
            await SendOkAsync(org, withFiles, Alice, $"m{i}", await UploadAsync(org, withFiles, Alice, TestFiles.Png()));
            await SendOkAsync(org, plain, Alice, $"p{i}");
        }

        await CountStatementsAsync(org, plain); // warm up (plans, JIT)
        var baseline = await CountStatementsAsync(org, plain);
        var loaded = await CountStatementsAsync(org, withFiles);

        loaded.Statements.Should().BeLessThanOrEqualTo(baseline.Statements + 2);
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "attachments-perf.txt"), $"attachments-perf: plain {baseline.Statements} statements {baseline.Milliseconds:F1} ms; with 25 files {loaded.Statements} statements {loaded.Milliseconds:F1} ms" + Environment.NewLine);
    }

    private async Task<(int Statements, double Milliseconds)> CountStatementsAsync(Guid org, Guid channel)
    {
        var statements = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.query.text") is not null || activity.GetTagItem("db.statement") is not null)
                {
                    Interlocked.Increment(ref statements);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        var watch = Stopwatch.StartNew();
        var page = await ListAsync(org, channel, Alice, "?limit=50");
        watch.Stop();
        page["items"]!.AsArray().Count.Should().BeGreaterThan(20);
        return (statements, watch.Elapsed.TotalMilliseconds);
    }
}
