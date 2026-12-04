using Npgsql;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Organization.Application.Queries;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Organization.Infrastructure;

/// <summary>Reads for a member's requests; row-level security limits every statement to the entered organization.</summary>
internal sealed class OrganizationReadStore(DatabaseSession session) : IOrganizationReadStore, IOrganizationMembershipCheck, IMemberNames
{
    private const string IsActiveMemberSql = "SELECT 1 FROM organization.members WHERE account_id = $1 AND status = 'active'";

    private const string SelectActiveMembersSql = "SELECT account_id FROM organization.members WHERE account_id = ANY($1) AND status = 'active'";

    private const string ActiveNamesSql = "SELECT account_id, display_name FROM organization.members WHERE account_id = ANY($1) AND status = 'active'";

    // Folding on both sides: İ, I and ı become i (the database lower-casing alone leaves İ and ı as they are), then lower case. A name matches when it
    // starts with the query or has a word that does (a space before it). The member list is small per organization (one row per person), so this
    // is one pass over the organization's rows, bounded by the limit.
    private const string FindByNamePrefixSql = """
        SELECT account_id FROM organization.members
        WHERE status = 'active'
            AND (lower(translate(display_name, 'İIı', 'iii')) LIKE $1 ESCAPE '\' OR lower(translate(display_name, 'İIı', 'iii')) LIKE $2 ESCAPE '\')
        ORDER BY account_id
        LIMIT $3
        """;

    private const string GetSql = "SELECT id, name FROM organization.organizations WHERE id = $1";

    // Other people's emails are not even read: the database returns only the reader's own.
    private const string ListMembersSql = """
        SELECT account_id, display_name, CASE WHEN account_id = $1 THEN email END
        FROM organization.members
        WHERE status = 'active' AND account_id > $2
        ORDER BY account_id
        LIMIT $3
        """;

    public async Task<bool> IsActiveMemberAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(IsActiveMemberSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task<IReadOnlyList<Guid>> SelectActiveMembersAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(accountIds.Count, IOrganizationMembershipCheck.MaxAccountsPerSelection);
        if (accountIds.Count == 0)
        {
            return [];
        }

        await using var command = new NpgsqlCommand(SelectActiveMembersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var members = new List<Guid>(accountIds.Count);
        while (await reader.ReadAsync(cancellationToken))
        {
            members.Add(reader.GetGuid(0));
        }

        return members;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> FindActiveAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(accountIds.Count, IMemberNames.MaxAccountsPerLookup);
        var names = new Dictionary<Guid, string>(accountIds.Count);
        if (accountIds.Count == 0)
        {
            return names;
        }

        await using var command = new NpgsqlCommand(ActiveNamesSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            names[reader.GetGuid(0)] = reader.GetString(1);
        }

        return names;
    }

    public async Task<IReadOnlyList<Guid>> FindActiveByNamePrefixAsync(string query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var folded = NameSearch.Fold(query.Trim());
        if (folded.Length == 0 || folded.Length > IMemberNames.MaxNameQueryLength)
        {
            return [];
        }

        var pattern = NameSearch.EscapeLike(folded);
        await using var command = new NpgsqlCommand(FindByNamePrefixSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = pattern + "%" });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = "% " + pattern + "%" });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = IMemberNames.MaxNameMatches });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetGuid(0));
        }

        return found;
    }

    public async Task<OrganizationSummary?> GetAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(GetSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new OrganizationSummary(reader.GetGuid(0), reader.GetString(1)) : null;
    }

    public async Task<IReadOnlyList<MemberEntry>> ListMembersAsync(Guid readerAccountId, Guid after, int count, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListMembersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = readerAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = after });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var members = new List<MemberEntry>(count);
        while (await reader.ReadAsync(cancellationToken))
        {
            var email = await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2);
            members.Add(new MemberEntry(reader.GetGuid(0), reader.GetString(1), email));
        }

        return members;
    }
}
