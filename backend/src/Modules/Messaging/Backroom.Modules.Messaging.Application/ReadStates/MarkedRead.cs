namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>A conversation "mark all read" marked, with the person's read state after it.</summary>
internal sealed record MarkedRead(Guid ConversationId, long LastReadSeq, long Version);
