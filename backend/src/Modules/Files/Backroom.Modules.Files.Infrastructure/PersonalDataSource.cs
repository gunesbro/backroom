using Npgsql;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Infrastructure;

/// <summary>
/// <see cref="IPersonalDataSource"/>: the uploader's own files that still exist, under row-level security, with no plan boundary and no check of the
/// original message (data rights are never limited by plan visibility). Keyset by id; not a hot path (the export and erasure tools page through it), so it
/// reads the uploader's rows through <c>files_uploader_created_idx</c> and sorts the account's files; the tools add an index when they arrive.
/// </summary>
internal sealed class PersonalDataSource(DatabaseSession session, IOrganizationContext context) : IPersonalDataSource
{
    private const string OwnFilesSql = """
        SELECT id, conversation_id, message_id, name, size, COALESCE(detected_type, declared_type), kind, created_at
        FROM files.files
        WHERE org_id = $1 AND uploader_account_id = $2 AND id > $3 AND status IN ('scanning', 'ready', 'attached')
        ORDER BY id
        LIMIT $4
        """;

    public async Task<IReadOnlyList<PersonalFile>> ListOwnFilesAsync(Guid accountId, Guid afterFileId, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IPersonalDataSource.MaxFiles);
        await using var command = new NpgsqlCommand(OwnFilesSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.") });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = afterFileId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<PersonalFile>(limit);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new PersonalFile(
                reader.GetGuid(0),
                reader.GetGuid(1),
                await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetGuid(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetString(5),
                FileKindNames.Parse(reader.GetString(6)),
                reader.GetFieldValue<DateTimeOffset>(7)));
        }

        return found;
    }
}
