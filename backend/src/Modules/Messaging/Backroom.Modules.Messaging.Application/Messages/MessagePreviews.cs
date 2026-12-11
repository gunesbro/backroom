using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// Previews for other modules: one query for the messages, one read check per distinct conversation. A message the plan hides has no preview and is named in
/// <see cref="MessagePreviewPage.Hidden"/> (docs/contracts/phase-2.md, flow 12: no notification shows hidden content); its conversation's boundary comes from the
/// node's cache (at most one probe per distinct conversation).
/// </summary>
internal sealed class MessagePreviews(IMessageStore messages, IConversationStore conversations, History.HistoryBoundaries boundaries) : IMessagePreviews
{
    public async Task<IReadOnlyDictionary<Guid, string>> ReadAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> messageIds, int maxLength, CancellationToken cancellationToken) =>
        (await ReadPageAsync(organizationId, accountId, messageIds, maxLength, cancellationToken)).Texts;

    public async Task<MessagePreviewPage> ReadPageAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> messageIds, int maxLength, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);
        var texts = new Dictionary<Guid, string>();
        var hidden = new HashSet<Guid>();
        if (messageIds.Count == 0)
        {
            return new MessagePreviewPage(texts, hidden);
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(messageIds.Count, IMessagePreviews.MaxMessages);
        var found = await messages.ListForPreviewAsync(messageIds, cancellationToken);
        var canRead = new Dictionary<Guid, bool>();
        foreach (var message in found)
        {
            if (!canRead.TryGetValue(message.ConversationId, out var allowed))
            {
                allowed = await conversations.FindAsync(organizationId, message.ConversationId, accountId, cancellationToken) is { CanRead: true };
                canRead[message.ConversationId] = allowed;
            }

            if (!allowed)
            {
                continue;
            }

            if (await boundaries.HidesAsync(message.ConversationId, message.Seq, cancellationToken))
            {
                hidden.Add(message.Id);
            }
            else if (message.Text is not null)
            {
                texts[message.Id] = MessageQuote.Truncate(message.Text, maxLength);
            }
        }

        return new MessagePreviewPage(texts, hidden);
    }
}
