namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>What <c>GET .../messages/{id}/seen</c> needs about the message.</summary>
internal sealed record SeenTarget(Guid ConversationId, Guid AuthorAccountId, long Seq, bool Deleted);
