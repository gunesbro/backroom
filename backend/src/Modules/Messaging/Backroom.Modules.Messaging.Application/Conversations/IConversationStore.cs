namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>Conversations and their memberships in the current unit of work, which row-level security limits to the entered organization.</summary>
internal interface IConversationStore
{
    /// <summary>The conversation as <paramref name="accountId"/> sees it, or <see langword="null"/> if the organization has no conversation with that id.</summary>
    Task<ConversationAccess?> FindAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>The account's open memberships in the organization, counted up to <paramref name="cap"/>.</summary>
    Task<int> CountOpenMembershipsAsync(Guid organizationId, Guid accountId, int cap, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the membership (a new row, or the account's earlier one reopened) and counts it on the conversation;
    /// <see langword="false"/> if it was already open, in which case nothing changes.
    /// </summary>
    Task<bool> OpenMembershipAsync(NewMembership membership, CancellationToken cancellationToken);

    /// <summary>Closes the account's open membership and uncounts it; <see langword="false"/> if there was none.</summary>
    Task<bool> CloseMembershipAsync(Guid organizationId, Guid conversationId, Guid accountId, DateTimeOffset leftAt, CancellationToken cancellationToken);

    /// <summary>
    /// The account's conversations (open membership, no threads): the ones that are not archived, or with
    /// <paramref name="archived"/> only the archived ones; after the row <paramref name="afterSortAt"/>, <paramref name="afterId"/> in the order newest message first (creation time when there is none), then id descending,
    /// at most <paramref name="count"/>. With <paramref name="withReadState"/> each entry also carries the account's read state and unread count
    /// (one statement: the page first, then one capped count per conversation of the page). With <paramref name="withParticipants"/> the entry of a DM or group DM
    /// also carries the other open members (at most 8), read for the page's rows in the same statement.
    /// </summary>
    Task<IReadOnlyList<ConversationEntry>> ListForAccountAsync(
        Guid organizationId, Guid accountId, bool archived, DateTimeOffset afterSortAt, Guid afterId, int count, bool withReadState, bool withParticipants, CancellationToken cancellationToken);

    /// <summary>The accounts among <paramref name="accountIds"/> that may read the conversation (<see cref="ConversationAccess.CanRead"/>), in one statement.</summary>
    Task<IReadOnlyList<Guid>> FilterReadersAsync(Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken);

    /// <summary>The conversations among <paramref name="conversationIds"/> the account may read, in one statement.</summary>
    Task<IReadOnlySet<Guid>> ReadableConversationsAsync(Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken);

    /// <summary>
    /// The conversation with the account's role in it, or <see langword="null"/> if the organization has none with
    /// that id. With <paramref name="forUpdate"/> the conversation row is locked until the unit of work ends: every
    /// membership and management change starts with it, so those changes run one at a time per conversation. The
    /// role is then read after the lock is held, so it is the committed one, never the one from before a lock wait.
    /// </summary>
    Task<ConversationDetails?> GetAsync(Guid organizationId, Guid conversationId, Guid accountId, bool forUpdate, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a membership as <c>member</c> for each account that has none open (new rows, or earlier ones reopened) and
    /// counts them on the conversation, in one statement; returns the accounts whose membership was opened.
    /// </summary>
    Task<IReadOnlyList<Guid>> OpenMembershipsAsync(
        Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> accountIds, DateTimeOffset joinedAt, long joinedSeq, Guid addedBy, CancellationToken cancellationToken);

    /// <summary>Whether any of the accounts already holds <paramref name="cap"/> open memberships in the organization, in one statement.</summary>
    Task<bool> AnyAtMembershipLimitAsync(Guid organizationId, IReadOnlyCollection<Guid> accountIds, int cap, CancellationToken cancellationToken);

    /// <summary>The conversation's open members after <paramref name="after"/> by account id, at most <paramref name="count"/>.</summary>
    Task<IReadOnlyList<ConversationMember>> ListMembersAsync(Guid organizationId, Guid conversationId, Guid after, int count, CancellationToken cancellationToken);

    /// <summary>The open member who joined earliest (ties: the lowest account id), if the conversation has a member.</summary>
    Task<Guid?> EarliestMemberAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken);

    /// <summary>
    /// Makes <paramref name="ownerAccountId"/> the private channel's owner (its member row and the conversation's copy)
    /// and <paramref name="previousOwnerAccountId"/> a plain member. The caller holds the conversation row lock.
    /// <see langword="false"/>, with nothing written, if the new owner holds no open membership: an owner is always a
    /// current member.
    /// </summary>
    Task<bool> SetOwnerAsync(Guid organizationId, Guid conversationId, Guid? previousOwnerAccountId, Guid ownerAccountId, CancellationToken cancellationToken);

    /// <summary>
    /// Renames the channel (when <paramref name="name"/> is given) and sets its description (when
    /// <paramref name="setDescription"/>), taking the next change number. <see langword="null"/> if
    /// <paramref name="uniqueName"/> is set (a public channel) and another open public channel has that name.
    /// </summary>
    Task<ConversationChange?> UpdateAsync(
        Guid organizationId, Guid conversationId, string? name, string? nameKey, bool setDescription, string? description, bool uniqueName, CancellationToken cancellationToken);

    /// <summary>
    /// Archives the conversation at <paramref name="archivedAt"/>, or reopens it with <see langword="null"/>, taking the
    /// next change number. <see langword="null"/> if reopening a public channel whose name another open public channel
    /// has taken meanwhile.
    /// </summary>
    Task<ConversationChange?> SetArchivedAsync(Guid organizationId, Guid conversationId, DateTimeOffset? archivedAt, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the conversation's next change number after a membership or ownership change and returns the conversation
    /// as it is now. The caller holds the conversation row lock.
    /// </summary>
    Task<ConversationChange> TouchAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken);

    /// <summary>
    /// Locks the conversation row until the unit of work ends, then reads it as <see cref="FindAsync"/> does (in a statement of its own, so
    /// what committed during the wait is seen). <see langword="null"/> if there is no such conversation. Changes to a conversation's messages
    /// that must check something under the lock (reactions, pins) start here; for a thread, the thread's row is the one locked.
    /// </summary>
    Task<ConversationAccess?> LockForChangeAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// The thread of <paramref name="rootMessageId"/> in <paramref name="parentConversationId"/>: created with <paramref name="threadId"/>, or the
    /// one a concurrent first reply created (Phase 2 step 12). Takes no conversation row lock of the parent.
    /// </summary>
    Task<Guid> CreateThreadAsync(
        Guid organizationId, Guid threadId, Guid parentConversationId, Guid rootMessageId, Guid createdBy, DateTimeOffset createdAt, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the next change number of a conversation that is not archived and holds its row lock until the unit of work ends;
    /// <see langword="null"/> if it is archived (or unknown).
    /// </summary>
    Task<long?> TouchOpenAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken);

    /// <summary>How many open private channels the organization has: a number and nothing else.</summary>
    Task<int> CountOpenPrivateChannelsAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>The channels the account created since <paramref name="since"/>, counted up to <paramref name="cap"/>.</summary>
    Task<RecentCount> RecentChannelCreationsAsync(Guid organizationId, Guid accountId, DateTimeOffset since, int cap, CancellationToken cancellationToken);

    /// <summary>The memberships of other people the account opened since <paramref name="since"/>, counted up to <paramref name="cap"/>.</summary>
    Task<RecentCount> RecentMemberAdditionsAsync(Guid organizationId, Guid accountId, DateTimeOffset since, int cap, CancellationToken cancellationToken);

    /// <summary>
    /// The open DM or group DM with this <paramref name="pairKey"/> as the account's list shows it, in one statement that also requires the account's open
    /// membership; <see langword="null"/> if there is none (or a leave or a conversion took the key meanwhile).
    /// </summary>
    Task<ConversationEntry?> GetEntryByPairKeyAsync(Guid organizationId, string pairKey, Guid accountId, bool withReadState, bool withParticipants, CancellationToken cancellationToken);

    /// <summary>
    /// Inserts the DM or group DM; <see langword="false"/>, with nothing written, if one with the same pair key exists. A request that races
    /// another one waits here for the other's commit (the unique index) and gets <see langword="false"/>.
    /// </summary>
    Task<bool> AddDirectAsync(NewDirectConversation conversation, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a <c>member</c> membership for each account of the DM just inserted (joined at sequence 0, each its own <c>added_by</c>, so the brake
    /// of additions does not count them) and sets <c>member_count</c>, in one statement.
    /// </summary>
    Task OpenDirectMembershipsAsync(Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> accountIds, DateTimeOffset joinedAt, CancellationToken cancellationToken);

    /// <summary>The conversation as the account's list shows it (the account must hold an open membership), in one statement; <see langword="null"/> if it does not.</summary>
    Task<ConversationEntry?> GetEntryAsync(Guid organizationId, Guid conversationId, Guid accountId, bool withReadState, bool withParticipants, CancellationToken cancellationToken);

    /// <summary>The other open members of the conversation, at most 8, sorted by account id.</summary>
    Task<IReadOnlyList<Guid>> ListParticipantsAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>Clears the group DM's pair key (a member left), so the same people open a new group. The caller holds the conversation row lock.</summary>
    Task ClearPairKeyAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken);

    /// <summary>
    /// Turns the group DM into a private channel named <paramref name="name"/> owned by <paramref name="ownerAccountId"/> (who must hold an open
    /// membership; its role becomes <c>owner</c>), clears the pair key and takes the next change number. <see langword="null"/>, with nothing written,
    /// if the conversation is not a group DM or the owner holds no open membership. The caller holds the conversation row lock.
    /// </summary>
    Task<ConversationChange?> ConvertToPrivateChannelAsync(Guid organizationId, Guid conversationId, string name, string nameKey, Guid ownerAccountId, CancellationToken cancellationToken);

    /// <summary>The DMs and group DMs the account created since <paramref name="since"/>, counted up to <paramref name="cap"/>.</summary>
    Task<RecentCount> RecentDirectMessageCreationsAsync(Guid organizationId, Guid accountId, DateTimeOffset since, int cap, CancellationToken cancellationToken);
}
