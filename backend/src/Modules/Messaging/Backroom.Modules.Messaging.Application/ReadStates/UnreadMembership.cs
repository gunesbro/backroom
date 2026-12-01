namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>A conversation of the person's open memberships with messages after their read state, for "mark all read".</summary>
/// <param name="Kind">One of <c>ConversationKinds</c>.</param>
/// <param name="SeenSeq">The person's <c>seen_seq</c> before marking (0 without a row).</param>
internal sealed record UnreadMembership(Guid ConversationId, string Kind, long LastMessageSeq, long SeenSeq);
