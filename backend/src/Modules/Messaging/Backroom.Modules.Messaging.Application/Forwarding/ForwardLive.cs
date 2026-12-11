using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Forwarding;

/// <summary>The live form of the forward shape of a copy.</summary>
internal static class ForwardLive
{
    public static LiveForward Of(ForwardView view, IReadOnlyList<LiveAttachment>? attachments = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new LiveForward(
            new LiveForwardSource(view.SourceKind, view.SourceName),
            view.Deleted,
            view.OriginalMessageId,
            view.OriginalConversationId,
            view.ThreadId,
            view.RootMessageId,
            view.AuthorAccountId,
            view.Blocks is null ? null : StoredBlocks.ToLive(view.Blocks),
            view.Text,
            view.CreatedAt,
            attachments is { Count: > 0 } ? attachments : null);
    }
}
