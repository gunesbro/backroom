namespace Backroom.Modules.Files.Contracts;

/// <summary>
/// The data source of the data-rights tools (docs/contracts/phase-2.md, flow 12 "Data rights are never limited by plan visibility"; decision 33): a
/// person's own uploaded files, read for their personal-data export and their erasure. It ignores the plan's visibility boundary on purpose: a file
/// attached to a hidden message is stored personal data, so the export includes it and the erasure covers it. Never used for anything a member sees in
/// the product. The tools themselves come after Phase 2; until then this is the tested rule they build on.
/// </summary>
public interface IPersonalDataSource
{
    /// <summary>The most files one call returns.</summary>
    public const int MaxFiles = 1000;

    /// <summary>
    /// The account's own files that still exist (scanning, ready or attached; never rejected, deleted or expired ones), oldest first by id after
    /// <paramref name="afterFileId"/> (<see cref="Guid.Empty"/> for the first page), at most <paramref name="limit"/> (1 to <see cref="MaxFiles"/>).
    /// Runs in the current unit of work, which row-level security limits to the entered organization. Names are personal data and are never logged.
    /// </summary>
    Task<IReadOnlyList<PersonalFile>> ListOwnFilesAsync(Guid accountId, Guid afterFileId, int limit, CancellationToken cancellationToken);
}

/// <summary>One of a person's own files as the data-rights tools read it; <paramref name="MessageId"/> is the message that carries it, if any.</summary>
public sealed record PersonalFile(Guid FileId, Guid ConversationId, Guid? MessageId, string Name, long Size, string ContentType, FileKind Kind, DateTimeOffset CreatedAt);
