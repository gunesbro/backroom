using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// <c>messaging.message-posted.v1</c> → feed rows (docs/contracts/phase-2.md, "Server details (step 13)"). One row per person and message,
/// by precedence mention, quoted reply, thread reply, direct message. Never for the author, never for someone who cannot read the
/// conversation now (the same check as reading it; a thread's access is its parent's), never for a message that was deleted since.
/// A channel message that mentions nobody, quotes nobody and is not in a thread writes nothing. Muting does not matter here: it changes
/// what Notifications delivers and what counts, not what the feed holds.
/// </summary>
internal sealed class MessagePostedFeedHandler(IFeedStore store, IConversationReadAccess conversations, FeedWriter writer)
    : IIntegrationEventHandler<MessagePosted>
{
    public async Task HandleAsync(MessagePosted integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var organizationId = integrationEvent.OrgId;
        var conversationId = integrationEvent.ChannelId;

        // A deleted message has no content to point at; its mention rows went with it.
        if (await store.FindMessageAsync(organizationId, integrationEvent.MessageId, cancellationToken) is not { Deleted: false })
        {
            await store.CompletePendingAsync(organizationId, integrationEvent.EventId, cancellationToken);
            return;
        }

        // Added in order of precedence: the first kind an account gets stays.
        var candidates = new Dictionary<Guid, string>();
        foreach (var account in await store.MentionedAccountsAsync(organizationId, integrationEvent.MessageId, cancellationToken))
        {
            candidates.TryAdd(account, ActivityKinds.Mention);
        }

        if (integrationEvent.ReplyToAuthorAccountId is { } quotedAuthor)
        {
            candidates.TryAdd(quotedAuthor, ActivityKinds.QuotedReply);
        }

        if (integrationEvent.ThreadId is { } threadId)
        {
            Guid? after = null;
            while (candidates.Count < FeedWriter.MaxRecipients)
            {
                var followers = await store.FollowersAsync(organizationId, threadId, after, IConversationReadAccess.MaxBatch, cancellationToken);
                foreach (var follower in followers)
                {
                    candidates.TryAdd(follower, ActivityKinds.ThreadReply);
                }

                if (followers.Count < IConversationReadAccess.MaxBatch)
                {
                    break;
                }

                after = followers[^1];
            }
        }
        else if (integrationEvent.ConversationKind is ConversationKinds.Dm or ConversationKinds.GroupDm)
        {
            // A new message of a DM or group DM concerns every other member. A reply in a DM's thread concerns its followers instead.
            foreach (var member in await store.OpenMembersAsync(organizationId, conversationId, IConversationReadAccess.MaxBatch, cancellationToken))
            {
                candidates.TryAdd(member, ActivityKinds.DirectMessage);
            }
        }

        // A retry that comes after an edit already gave someone a mention row for this message must not add a second row (queues are independent).
        candidates.Remove(integrationEvent.AuthorAccountId);
        var already = await store.AccountsWithRowForMessageAsync(organizationId, integrationEvent.MessageId, candidates.Keys.Take(FeedWriter.MaxRecipients).ToList(), cancellationToken);
        foreach (var account in already)
        {
            candidates.Remove(account);
        }

        var readers = await conversations.ReadersAsync(organizationId, conversationId, candidates.Keys, cancellationToken);
        await writer.WriteAsync(
            organizationId,
            integrationEvent.EventId,
            readers.Select(account => new FeedEntry(account, candidates[account])),
            conversationId,
            integrationEvent.MessageId,
            integrationEvent.AuthorAccountId,
            cancellationToken);
    }
}
