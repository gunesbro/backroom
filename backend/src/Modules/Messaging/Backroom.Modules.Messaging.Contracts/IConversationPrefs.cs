namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// A person's own conversation prefs for other modules (docs/contracts/phase-2.md, "Server details (step 17)"). Today only mute, which
/// Notifications reads when it decides who is told (from Phase 2 step 29). Personal data: the answer names conversations of one person and is
/// never shown to anyone else.
/// </summary>
public interface IConversationPrefs
{
    /// <summary>The most conversation ids one call reads.</summary>
    public const int MaxConversations = 500;

    /// <summary>
    /// The conversations among <paramref name="conversationIds"/> (at most <see cref="MaxConversations"/>) the account has muted at this moment
    /// (a mute with no end, or one that ends in the future), in one statement in the current unit of work, which row-level security limits to the
    /// entered organization. A conversation the account has no prefs for is not muted. Never fails for an unknown conversation.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetMutedAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken);
}
