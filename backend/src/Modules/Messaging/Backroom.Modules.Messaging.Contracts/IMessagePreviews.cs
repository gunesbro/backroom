namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// Message previews for modules that show a message outside its conversation (the bell, notifications). Goes through the
/// same read check as reading the conversation, so a person who lost access, a deleted message or an unknown id gets
/// no entry. Never logged.
/// </summary>
public interface IMessagePreviews
{
    /// <summary>The most ids one call reads.</summary>
    public const int MaxMessages = 100;

    /// <summary>
    /// At most <paramref name="maxLength"/> UTF-16 characters (plain text, cut back to a text element boundary) of each message the account may read; the
    /// others are left out of the answer. Runs in the current unit of work, which row-level security limits to the entered organization.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> ReadAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> messageIds, int maxLength, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="ReadAsync"/>, and also names the messages of readable conversations that the plan hides (deleted ones included), so a list of
    /// entries can leave them out. One query for the messages, as <see cref="ReadAsync"/>.
    /// </summary>
    Task<MessagePreviewPage> ReadPageAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> messageIds, int maxLength, CancellationToken cancellationToken);
}
