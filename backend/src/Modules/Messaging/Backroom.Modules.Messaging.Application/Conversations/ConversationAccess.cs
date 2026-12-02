using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>What membership decisions need about one conversation, as seen by one account.</summary>
/// <param name="Kind">One of <see cref="ConversationKinds"/>: the conversation's own kind (<c>thread</c> for a thread).</param>
/// <param name="Archived">Whether the conversation is archived; for a thread, whether its parent is (a thread is never archived itself).</param>
/// <param name="ChangeSeq">The conversation's own change counter (the number of its latest change), read without a lock.</param>
/// <param name="IsMember">Whether the account holds an open membership; for a thread, of its parent (a thread has no members).</param>
/// <param name="ParentConversationId">For a thread, the conversation its root is in; <see langword="null"/> for every other kind.</param>
/// <param name="ParentKind">For a thread, the parent's kind; <see langword="null"/> for every other kind.</param>
internal sealed record ConversationAccess(
    string Kind, bool Archived, long ChangeSeq, bool IsMember, Guid? ParentConversationId = null, string? ParentKind = null)
{
    /// <summary>Whether this is a thread (docs/contracts/phase-2.md, flow 1 "Threads").</summary>
    public bool IsThread => string.Equals(Kind, ConversationKinds.Thread, StringComparison.Ordinal);

    /// <summary>
    /// Whether the conversation reads like a public channel: a public channel, or a thread of one (read access is the parent's). Moderators'
    /// rights in public channels follow it too.
    /// </summary>
    public bool IsPublicChannel => string.Equals(ParentKind ?? Kind, ConversationKinds.PublicChannel, StringComparison.Ordinal);

    /// <summary>
    /// Read access (docs/contracts/phase-2.md, flow 1): a public channel, or a conversation of another kind the account
    /// is a member of. An archived conversation stays readable (and read-only, see <see cref="CanPost"/>). A thread's read
    /// access is its parent's (Phase 2 step 12): <see cref="IsMember"/> and <see cref="Archived"/> already describe the parent.
    /// A thread row without a parent is never readable.
    /// </summary>
    public bool CanRead => (!IsThread || ParentConversationId is not null) && (IsPublicChannel || IsMember);

    /// <summary>
    /// The right to post ("HTTP APIs": member; channels: joined, not archived): read access, an open membership and a
    /// conversation that is not archived. Every write of content asks this, never <see cref="CanRead"/>. For a thread, the parent's.
    /// </summary>
    public bool CanPost => CanRead && IsMember && !Archived;
}
