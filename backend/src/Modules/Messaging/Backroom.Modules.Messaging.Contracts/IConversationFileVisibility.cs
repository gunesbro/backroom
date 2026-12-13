namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// Which attached files a conversation's Files tab may list (docs/contracts/phase-2.md, "Server details (step 25, tabs)"; "Modules": Files → Messaging). Files owns the
/// list (names, kinds, the keyset), Messaging decides what the plan and the messages allow: a file is listable only when the message that carries it is live, lives
/// in the conversation (or in a thread of it) and is not hidden by the plan's history boundary of its own conversation. The caller has checked that the account may read
/// the conversation. A forwarded copy never makes a file listable (it carries no attachment row of its own).
/// </summary>
public interface IConversationFileVisibility
{
    /// <summary>The most files one <see cref="FilterAsync"/> call takes.</summary>
    public const int MaxBatch = 200;

    /// <summary>
    /// The moment before which the plan hides messages (<c>now − visibleHistoryDays</c>), or <see langword="null"/> when nothing is hidden. Files uses it to stop
    /// walking files that can only belong to hidden messages. Same unit of work as <see cref="FilterAsync"/>.
    /// </summary>
    ValueTask<DateTimeOffset?> VisibleFromAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The files among <paramref name="fileIds"/> (at most <see cref="MaxBatch"/>) that the Files tab of <paramref name="conversationId"/> may list, each with the
    /// message that carries it, in one statement however many conversations the carriers are in. Runs in the current unit of work, which row-level security limits to
    /// the entered organization.
    /// </summary>
    Task<IReadOnlyList<ListableFile>> FilterAsync(Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken);
}

/// <summary>
/// A file the Files tab may list and the message that carries it. For a message that is a reply in a thread of the asked conversation (a file of a reply is
/// uploaded to the parent, so it is listed there) <c>ThreadId</c> is the thread's conversation id and <c>RootMessageId</c> its root message (the way a thread is
/// reached); both are <see langword="null"/> for a message of the asked conversation itself.
/// </summary>
public sealed record ListableFile(Guid FileId, Guid MessageId, Guid? ThreadId = null, Guid? RootMessageId = null);
