namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>A reader's <c>seen_seq</c> in a conversation moved from <paramref name="AfterSeq"/> (exclusive) to <paramref name="UpToSeq"/>.</summary>
internal sealed record SeenAdvance(Guid ConversationId, long AfterSeq, long UpToSeq);
