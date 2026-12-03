using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>The read check of the feed writer: the same one every read uses, applied to the recipients at write time.</summary>
internal static class FeedReaders
{
    /// <summary>
    /// The accounts among <paramref name="accountIds"/> that are active organization members and may read the conversation now (a thread's
    /// access is its parent's). Owner and Admin roles give no access to a private conversation, so they are not in the answer either. In
    /// batches of <see cref="IConversationReadAccess.MaxBatch"/>.
    /// </summary>
    public static async Task<HashSet<Guid>> ReadersAsync(
        this IConversationReadAccess conversations, Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        ArgumentNullException.ThrowIfNull(accountIds);
        var readers = new HashSet<Guid>();
        var all = accountIds.ToArray();
        for (var offset = 0; offset < all.Length; offset += IConversationReadAccess.MaxBatch)
        {
            var batch = all.AsMemory(offset, Math.Min(IConversationReadAccess.MaxBatch, all.Length - offset)).ToArray();
            readers.UnionWith(await conversations.FilterReadersAsync(organizationId, conversationId, batch, cancellationToken));
        }

        return readers;
    }
}
