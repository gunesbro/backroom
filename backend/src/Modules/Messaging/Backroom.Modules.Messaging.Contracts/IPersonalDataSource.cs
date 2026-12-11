namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// The data source of the data-rights tools (docs/contracts/phase-2.md, flow 12 "Data rights are never limited by plan visibility"; decision 33): a person's
/// own messages, read for their personal-data export and their erasure. It ignores the plan's visibility boundary on purpose: hidden messages are stored
/// personal data, so the export includes them and the erasure covers them. Never used for anything a member sees in the product. The tools themselves
/// come after Phase 2; until then this is the tested rule they build on.
/// </summary>
public interface IPersonalDataSource
{
    /// <summary>The most messages one call returns.</summary>
    public const int MaxMessages = 1000;

    /// <summary>
    /// The account's own messages that have content (tombstones have none), oldest first by id after <paramref name="afterMessageId"/> (<see cref="Guid.Empty"/>
    /// for the first page), at most <paramref name="limit"/> (1 to <see cref="MaxMessages"/>). Runs in the current unit of work, which row-level security
    /// limits to the entered organization. The content is personal data and is never logged.
    /// </summary>
    Task<IReadOnlyList<PersonalMessage>> ListOwnMessagesAsync(Guid accountId, Guid afterMessageId, int limit, CancellationToken cancellationToken);
}
