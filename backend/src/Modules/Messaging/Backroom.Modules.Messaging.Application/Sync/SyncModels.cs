using Backroom.Modules.Messaging.Application.Sidebar;
using Backroom.Modules.Messaging.Application.Threads;

namespace Backroom.Modules.Messaging.Application.Sync;

/// <summary>
/// A person's feed row as sync returns it (ids only). <see cref="ConversationId"/> and <see cref="MessageId"/> are absent for kinds that
/// name neither (<c>invitation_accepted</c>). <see cref="Hidden"/>: the message lies below the plan boundary (the row is left out of every answer).
/// </summary>
internal sealed record SyncActivity(long FeedSeq, string Kind, Guid? ConversationId, Guid? MessageId, Guid ActorAccountId, DateTimeOffset CreatedAt, bool Hidden = false);

/// <summary>The account's place in its feed: the highest number written (0 without a cursor row) and the lowest one still stored.</summary>
internal readonly record struct FeedPosition(long LastSeq, long? OldestSeq);

/// <summary>The person's read state of a conversation as sync carries it (unread capped at 100); <c>SeenSeq</c> is the highest position their automatic reads reported.</summary>
internal sealed record SyncReadState(long LastReadSeq, long Version, long SeenSeq, int UnreadCount);

/// <summary>
/// One open membership's conversation: the compact state of the delta and, with the name, the creation time and the participants, the item
/// of the snapshot. <see cref="ReadState"/> is present only with <c>Features:ReadState</c>, <see cref="Prefs"/> only with <c>Features:SidebarPrefs</c>. <see cref="Boundary"/> is the plan's history boundary (docs/contracts/phase-2.md, flow 12), <see langword="null"/> when nothing is hidden.
/// </summary>
internal sealed record SyncConversation(
    Guid Id, string Kind, string? Name, DateTimeOffset CreatedAt, long ChangeSeq, long LastMessageSeq, bool Archived,
    SyncReadState? ReadState, IReadOnlyList<Guid>? ParticipantAccountIds, ConversationPrefs? Prefs = null, History.HistoryBoundary? Boundary = null);

/// <summary>A mention of the person that is still after their read position, read from the source tables.</summary>
internal sealed record OpenMention(Guid ConversationId, Guid MessageId, long Seq);

/// <summary>ADR 0011: <see cref="Pending"/> while a recent change's feed rows are not written yet, <see cref="Degraded"/> while one is stuck.</summary>
internal readonly record struct SyncFlags(bool Pending, bool Degraded);

/// <summary>
/// A page of the delta. <see cref="Cursor"/> is set on the last page only (<see cref="Next"/> is then <see langword="null"/>); so are the person's
/// <see cref="Sections"/>, with <c>Features:SidebarPrefs</c>.
/// </summary>
internal sealed record DeltaPage(
    long Epoch, IReadOnlyList<SyncActivity> Activity, IReadOnlyList<SyncConversation> Conversations, string? Next, string? Cursor, SyncFlags Flags,
    IReadOnlyList<SidebarSection>? Sections = null);

/// <summary>A page of the snapshot; <see cref="FollowedThreads"/>, <see cref="OpenMentions"/> and (with <c>Features:SidebarPrefs</c>) <see cref="Sections"/> come with the first page only.</summary>
internal sealed record SnapshotPage(
    long Epoch, string Cursor, IReadOnlyList<SyncConversation> Conversations, string? Next,
    IReadOnlyList<FollowedThread>? FollowedThreads, IReadOnlyList<OpenMention>? OpenMentions, IReadOnlyList<SidebarSection>? Sections = null);
