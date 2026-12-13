using Backroom.Modules.Messaging.Application.History;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>What Files may list in a conversation's Files tab (<see cref="IConversationFileVisibility"/>): the rules and the one statement are in <see cref="IConversationTabStore.FilterFilesAsync"/>.</summary>
internal sealed class ConversationFileVisibility(IConversationTabStore tabs, HistoryBoundaries boundaries) : IConversationFileVisibility
{
    public ValueTask<DateTimeOffset?> VisibleFromAsync(CancellationToken cancellationToken) => boundaries.VisibleFromAsync(cancellationToken);

    public async Task<IReadOnlyList<ListableFile>> FilterAsync(
        Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        if (fileIds.Count == 0)
        {
            return [];
        }

        if (fileIds.Count > IConversationFileVisibility.MaxBatch)
        {
            throw new ArgumentException("A batch takes at most " + IConversationFileVisibility.MaxBatch + " files.", nameof(fileIds));
        }

        return await tabs.FilterFilesAsync(organizationId, conversationId, fileIds, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken);
    }
}
