namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// Whether an account may read a conversation, for modules that hand out access to it (Realtime's group
/// subscriptions; later notifications, files and search). Phase 2 step 1 (docs/contracts/phase-2.md, flow 1): an open
/// (not archived) public channel of the organization, or any other open conversation the account is an open member
/// of. Threads (read access of the parent) and archived conversations (read-only, still readable) arrive with their
/// steps; until then they are refused. Since Phase 2 step 7 an archived conversation is readable by whoever could read it before (and read-only: see <see cref="CanPostAsync"/>); only threads are still refused. The caller has checked the organization membership. Every refusal looks the
/// same, so callers answer "not found" whether the conversation is unknown, of another organization or unreadable.
/// </summary>
public interface IConversationReadAccess
{
    /// <summary>Runs in the current unit of work, which row-level security limits to the entered organization.</summary>
    Task<bool> CanReadAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the account may post in the conversation: it may read it, holds an open membership and the conversation
    /// is not archived (an archived conversation is readable and read-only). Callers that store content for a
    /// conversation (uploads) ask this, not <see cref="CanReadAsync"/>. Same unit of work as above.
    /// </summary>
    Task<bool> CanPostAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the account holds an open membership of the conversation (of any kind, archived or not), for callers that
    /// must tell a member from a reader of a public channel (Realtime's late removal). Same unit of work as above.
    /// </summary>
    Task<bool> IsMemberAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the account may post in the thread <paramref name="threadId"/> of the conversation <paramref name="conversationId"/> (Phase 2
    /// step 12): the thread exists, its parent is that conversation, and the account may post in the parent (<see cref="CanPostAsync"/>; a
    /// thread's access is its parent's). For Realtime's typing check in threads. Same unit of work as above.
    /// </summary>
    Task<bool> CanPostInThreadAsync(Guid organizationId, Guid conversationId, Guid threadId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the conversation is a public channel (or a thread of one) the account may read: moderation of others' content (<c>files.remove-others-public</c>,
    /// <c>messages.remove-others-public</c>) reaches public channels only. Same unit of work as above.
    /// </summary>
    Task<bool> IsPublicChannelAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>The most accounts or conversations one batch call takes.</summary>
    public const int MaxBatch = 500;

    /// <summary>
    /// The accounts among <paramref name="accountIds"/> (at most <see cref="MaxBatch"/>) that are active members of the entered
    /// organization and may read the conversation, in two statements however many accounts there are. Organization members only, so a
    /// removed member or anyone outside the organization (a guest) is never in the answer. Same unit of work as above.
    /// </summary>
    Task<IReadOnlyList<Guid>> FilterReadersAsync(
        Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken);

    /// <summary>
    /// The conversations among <paramref name="conversationIds"/> (at most <see cref="MaxBatch"/>) the account may read now, in one
    /// statement. The caller has checked the organization membership. Same unit of work as above.
    /// </summary>
    Task<IReadOnlySet<Guid>> ReadableConversationsAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken);
}
