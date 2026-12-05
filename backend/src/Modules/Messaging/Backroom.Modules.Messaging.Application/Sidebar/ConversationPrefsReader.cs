using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>A person's conversation prefs for other modules: one statement per call, the account named by the caller's own code (never a request).</summary>
internal sealed class ConversationPrefsReader(ISidebarStore store, TimeProvider timeProvider) : IConversationPrefs
{
    public async Task<IReadOnlySet<Guid>> GetMutedAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversationIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(conversationIds.Count, IConversationPrefs.MaxConversations);
        return conversationIds.Count == 0
            ? new HashSet<Guid>()
            : await store.GetMutedAsync(organizationId, accountId, conversationIds, timeProvider.GetUtcNow(), cancellationToken);
    }
}
