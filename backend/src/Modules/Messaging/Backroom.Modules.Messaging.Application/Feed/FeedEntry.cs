namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>One person's row to write: the kind decided by the precedence rules.</summary>
internal readonly record struct FeedEntry(Guid AccountId, string Kind);

/// <summary>A row that was written, with its number in the person's feed.</summary>
internal readonly record struct WrittenFeedRow(Guid AccountId, long Seq, string Kind);

/// <summary>What the feed writer needs to know about an edited message.</summary>
internal sealed record EditedMessageInfo(Guid AuthorAccountId, Guid ConversationId, bool Deleted);
