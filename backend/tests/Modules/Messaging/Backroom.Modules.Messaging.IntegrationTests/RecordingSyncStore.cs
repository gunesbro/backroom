using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Sync;
using Backroom.Modules.Messaging.Infrastructure;
using Npgsql;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>Records <c>transaction_isolation</c> as the request's own transaction sees it, each time the real store is used.</summary>
internal sealed class RecordingSyncStore(SyncStore inner, DatabaseSession session, IsolationRecorder recorder) : ISyncStore
{
    public async Task<FeedPosition> GetFeedPositionAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken)
    {
        await RecordAsync(cancellationToken);
        return await inner.GetFeedPositionAsync(organizationId, accountId, cancellationToken);
    }

    public Task<IReadOnlyList<SyncActivity>> ListActivityAsync(Guid organizationId, Guid accountId, long afterSeq, int count, DateTimeOffset? visibleFrom, CancellationToken cancellationToken) =>
        inner.ListActivityAsync(organizationId, accountId, afterSeq, count, visibleFrom, cancellationToken);

    public Task<IReadOnlySet<Guid>> OpenMembershipsAmongAsync(Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken) =>
        inner.OpenMembershipsAmongAsync(organizationId, accountId, conversationIds, cancellationToken);

    public async Task<IReadOnlyList<SyncConversation>> ListConversationsAsync(
        Guid organizationId, Guid accountId, Guid afterId, int count, bool withReadState, bool withParticipants, DateTimeOffset? visibleFrom, CancellationToken cancellationToken)
    {
        await RecordAsync(cancellationToken);
        return await inner.ListConversationsAsync(organizationId, accountId, afterId, count, withReadState, withParticipants, visibleFrom, cancellationToken);
    }

    public Task<IReadOnlyList<OpenMention>> ListOpenMentionsAsync(Guid organizationId, Guid accountId, int scanLimit, int count, DateTimeOffset? visibleFrom, CancellationToken cancellationToken) =>
        inner.ListOpenMentionsAsync(organizationId, accountId, scanLimit, count, visibleFrom, cancellationToken);

    public Task<SyncFlags> GetFlagsAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken) =>
        inner.GetFlagsAsync(organizationId, now, cancellationToken);

    private async Task RecordAsync(CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SHOW transaction_isolation", session.Connection, session.Transaction);
        recorder.Levels.Add((string)(await command.ExecuteScalarAsync(cancellationToken))!);
    }
}

internal sealed class IsolationRecorder
{
    public System.Collections.Concurrent.ConcurrentBag<string> Levels { get; } = [];
}
