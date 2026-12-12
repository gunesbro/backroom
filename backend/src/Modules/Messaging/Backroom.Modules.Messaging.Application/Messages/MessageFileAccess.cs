using Backroom.Modules.Messaging.Application.History;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// Whether an account may read a message that carries a file, or a forwarded copy of one (docs/contracts/phase-2.md, flow 6, step 5; "Server details (step 22)"),
/// asked by Files on every download. One statement finds the live message that carries the file and its live copies (at most
/// <see cref="ForwardingLimit"/> + 1 rows), one more tells which of their conversations the account can read now, and the plan's boundary is applied to each: a
/// message below it is not read, and a copy never makes a hidden original's files visible (the original must be visible too). A deleted message has no attachment
/// rows, so its files are refused at once; a member who left a private conversation or was removed is refused at once. Every refusal looks the same to the caller.
/// </summary>
internal sealed class MessageFileAccess(IMessageStore messages, Conversations.IConversationStore conversations, HistoryBoundaries boundaries) : IMessageFileAccess
{
    /// <summary>A message has at most 100 live copies (<c>messaging.forward_limit</c>); one more row is the message itself.</summary>
    private const int ForwardingLimit = 100;

    public async Task<bool> CanReadFileAsync(Guid organizationId, Guid fileId, Guid accountId, CancellationToken cancellationToken)
    {
        var carriers = await messages.FindFileCarriersAsync(organizationId, fileId, ForwardingLimit + 1, cancellationToken);
        if (carriers.Count == 0)
        {
            return false;
        }

        // The original's number: a copy never shows more than its original does.
        var original = carriers[0];
        if (await boundaries.HidesAsync(original.ConversationId, original.Seq, cancellationToken))
        {
            return false;
        }

        var conversationIds = new HashSet<Guid> { original.ConversationId };
        foreach (var carrier in carriers)
        {
            if (carrier.CopyConversationId is { } copyConversation)
            {
                conversationIds.Add(copyConversation);
            }
        }

        var readable = await conversations.ReadableConversationsAsync(organizationId, accountId, conversationIds, cancellationToken);
        if (readable.Contains(original.ConversationId))
        {
            return true;
        }

        foreach (var carrier in carriers)
        {
            if (carrier is { CopyConversationId: { } copyConversation, CopySeq: { } copySeq }
                && readable.Contains(copyConversation)
                && !await boundaries.HidesAsync(copyConversation, copySeq, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }
}
