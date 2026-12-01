namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>
/// An author of messages in a newly seen range, and their own newest message in it: the <c>seenUpToSeq</c> they are told, clipped so that
/// it says nothing about the reader's progress through other people's messages.
/// </summary>
internal sealed record SeenAuthor(Guid ConversationId, Guid AuthorAccountId, long SeenUpToSeq);
