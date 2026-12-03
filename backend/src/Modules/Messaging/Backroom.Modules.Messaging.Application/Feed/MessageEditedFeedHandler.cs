using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// <c>messaging.message-edited.v1</c> → a <c>mention</c> row for each account the new content mentions that the old one did not
/// (docs/contracts/phase-2.md, "Server details (step 13)"). Not for the author, not for someone who cannot read the conversation now, not
/// for someone who already has a feed row for the message (they were told about it), not for a message deleted since. The row points
/// at the readable conversation (a reply's thread belongs to its parent).
/// </summary>
internal sealed class MessageEditedFeedHandler(IFeedStore store, IConversationReadAccess conversations, FeedWriter writer)
    : IIntegrationEventHandler<MessageEdited>
{
    public async Task HandleAsync(MessageEdited integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var organizationId = integrationEvent.OrgId;
        var info = await store.FindMessageAsync(organizationId, integrationEvent.MessageId, cancellationToken);
        if (info is not { Deleted: false } || integrationEvent.AddedMentionAccountIds.Count == 0)
        {
            await store.CompletePendingAsync(organizationId, integrationEvent.EventId, cancellationToken);
            return;
        }

        var candidates = integrationEvent.AddedMentionAccountIds
            .Where(account => account != info.AuthorAccountId)
            .Distinct()
            .Take(FeedWriter.WriteBatchSize)
            .ToList();
        var already = await store.AccountsWithRowForMessageAsync(organizationId, integrationEvent.MessageId, candidates, cancellationToken);
        candidates.RemoveAll(already.Contains);
        var readers = await conversations.ReadersAsync(organizationId, info.ConversationId, candidates, cancellationToken);
        await writer.WriteAsync(
            organizationId,
            integrationEvent.EventId,
            readers.Select(account => new FeedEntry(account, ActivityKinds.Mention)),
            info.ConversationId,
            integrationEvent.MessageId,
            info.AuthorAccountId,
            cancellationToken);
    }
}
