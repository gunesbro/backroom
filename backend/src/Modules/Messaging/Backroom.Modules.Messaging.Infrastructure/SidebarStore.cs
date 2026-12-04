using Npgsql;
using NpgsqlTypes;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Sidebar;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// A person's prefs and sections (docs/contracts/phase-2.md, "Server details (step 17)"), under row-level security; every statement names the organization and
/// the account, and runs on the primary keys <c>(org_id, account_id, conversation_id)</c> and <c>(org_id, account_id, id)</c>. Every list is bounded (at most 52
/// sections, at most 500 conversations per batch). Ids and numbers in the statements' results; a section name is read only to answer its owner.
/// </summary>
internal sealed class SidebarStore(DatabaseSession session) : ISidebarStore
{
    // One statement: the row is created on the first change (the INSERT part says what each field becomes when there is no row, the DO UPDATE part
    // keeps a field that was not in the request), and "hidden: true" takes the conversation's newest message number inside the statement. The answer is the row
    // after the change with the numbers the prefs need; a muted_until that is infinity is reported as a flag, never read as a time.
    internal const string ApplyPrefsSql = """
        WITH cur AS (
            SELECT c.last_message_seq FROM messaging.conversations c
            WHERE c.org_id = $1 AND c.id = $3
                AND EXISTS (SELECT 1 FROM messaging.conversation_members m WHERE m.org_id = $1 AND m.conversation_id = $3 AND m.account_id = $2 AND m.left_at IS NULL)),
        changed AS (
            INSERT INTO messaging.conversation_prefs AS p (org_id, account_id, conversation_id, section_id, starred, hidden_until_seq, muted_until)
            SELECT $1, $2, $3,
                CASE WHEN $11 THEN $12 END,
                COALESCE($4 AND $5, false),
                CASE WHEN $6 AND $7 THEN cur.last_message_seq END,
                CASE WHEN $8 THEN (CASE WHEN $10 THEN 'infinity'::timestamptz ELSE $9 END) END
            FROM cur
            ON CONFLICT (org_id, account_id, conversation_id) DO UPDATE SET
                section_id = CASE WHEN $11 THEN EXCLUDED.section_id ELSE p.section_id END,
                starred = CASE WHEN $4 THEN EXCLUDED.starred ELSE p.starred END,
                hidden_until_seq = CASE WHEN $6 THEN EXCLUDED.hidden_until_seq ELSE p.hidden_until_seq END,
                muted_until = CASE WHEN $8 THEN EXCLUDED.muted_until ELSE p.muted_until END
            RETURNING p.section_id, p.starred, p.hidden_until_seq, p.muted_until)
        SELECT changed.section_id, changed.starred, changed.hidden_until_seq,
            CASE WHEN isfinite(changed.muted_until) THEN changed.muted_until END, COALESCE(changed.muted_until = 'infinity'::timestamptz, false), cur.last_message_seq
        FROM changed CROSS JOIN cur
        """;

    // A row that is back at its defaults goes (no row means defaults); a mute that has run out is a default too.
    private const string DeleteDefaultSql = """
        DELETE FROM messaging.conversation_prefs
        WHERE org_id = $1 AND account_id = $2 AND conversation_id = $3
            AND NOT starred AND section_id IS NULL AND hidden_until_seq IS NULL AND (muted_until IS NULL OR muted_until <= $4)
        """;

    internal const string GetPrefsSql = """
        SELECT conversation_id, section_id, starred, hidden_until_seq,
            CASE WHEN isfinite(muted_until) THEN muted_until END, COALESCE(muted_until = 'infinity'::timestamptz, false)
        FROM messaging.conversation_prefs
        WHERE org_id = $1 AND account_id = $2 AND conversation_id = ANY($3)
        """;

    internal const string GetMutedSql = """
        SELECT conversation_id FROM messaging.conversation_prefs
        WHERE org_id = $1 AND account_id = $2 AND conversation_id = ANY($3) AND muted_until > $4
        """;

    // A membership change holds this row exclusively (LockRowSql of the conversation store); a share lock on the key waits for it and does not block message
    // sends, which only update non-key columns.
    private const string LockConversationSql = "SELECT 1 FROM messaging.conversations WHERE org_id = $1 AND id = $2 FOR KEY SHARE";

    // The people who share a DM or group DM with the account; bounded by its open memberships (at most 10,000), so a few candidates per conversation at most.
    private const string DirectPartnersSql = """
        SELECT DISTINCT o.account_id
        FROM messaging.conversation_members m
        JOIN messaging.conversations c ON c.org_id = m.org_id AND c.id = m.conversation_id
        JOIN messaging.conversation_members o ON o.org_id = m.org_id AND o.conversation_id = m.conversation_id AND o.account_id <> m.account_id AND o.left_at IS NULL
        WHERE m.org_id = $1 AND m.account_id = $2 AND m.left_at IS NULL AND c.kind IN ('dm', 'group_dm')
        ORDER BY o.account_id
        LIMIT $3
        """;

    private const string HasCustomSectionSql = """
        SELECT 1 FROM messaging.sidebar_sections WHERE org_id = $1 AND account_id = $2 AND id = $3 AND kind = 'custom'
        """;

    private const string ListSectionsSql = """
        SELECT id, kind, name, position, collapsed, show, sort, max_items
        FROM messaging.sidebar_sections
        WHERE org_id = $1 AND account_id = $2
        LIMIT 52
        """;

    // The per-person lock makes the count and the insert one step for concurrent creates (a statement's snapshot is taken at its start, so the lock is a
    // statement of its own, before the one that counts).
    private const string LockSectionsSql = "SELECT pg_advisory_xact_lock(hashtextextended('sidebar:' || $1::text || ':' || $2::text, 17))";

    // The new section goes after every position the person has; the fixed sections' defaults are 0 and 1.
    private const string CreateSectionSql = """
        INSERT INTO messaging.sidebar_sections (org_id, account_id, id, kind, name, position)
        SELECT $1, $2, $3, 'custom', $4,
            COALESCE($5, LEAST(GREATEST(COALESCE((SELECT max(s.position) FROM messaging.sidebar_sections s WHERE s.org_id = $1 AND s.account_id = $2), 1), 1) + 1, 1000000000))
        WHERE (SELECT count(*) FROM messaging.sidebar_sections s WHERE s.org_id = $1 AND s.account_id = $2 AND s.kind = 'custom') < $6
        RETURNING id, kind, name, position, collapsed, show, sort, max_items
        """;

    private const string UpdateCustomSectionSql = """
        UPDATE messaging.sidebar_sections SET
            name = CASE WHEN $4 THEN $5 ELSE name END,
            position = CASE WHEN $6 THEN $7 ELSE position END,
            collapsed = CASE WHEN $8 THEN $9 ELSE collapsed END,
            show = CASE WHEN $10 THEN $11 ELSE show END,
            sort = CASE WHEN $12 THEN $13 ELSE sort END,
            max_items = CASE WHEN $14 THEN $15 ELSE max_items END
        WHERE org_id = $1 AND account_id = $2 AND id = $3 AND kind = 'custom'
        RETURNING id, kind, name, position, collapsed, show, sort, max_items
        """;

    // The insert values ($5 to $9, $16) are the defaults with the patch laid over them; on a conflict only the fields in the request change. The
    // conflict target is the partial unique index sidebar_sections_builtin_idx.
    private const string UpsertBuiltInSectionSql = """
        INSERT INTO messaging.sidebar_sections AS s (org_id, account_id, id, kind, position, collapsed, show, sort, max_items)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
        ON CONFLICT (org_id, account_id, kind) WHERE kind <> 'custom' DO UPDATE SET
            position = CASE WHEN $10 THEN EXCLUDED.position ELSE s.position END,
            collapsed = CASE WHEN $11 THEN EXCLUDED.collapsed ELSE s.collapsed END,
            show = CASE WHEN $12 THEN EXCLUDED.show ELSE s.show END,
            sort = CASE WHEN $13 THEN EXCLUDED.sort ELSE s.sort END,
            max_items = CASE WHEN $14 THEN EXCLUDED.max_items ELSE s.max_items END
        RETURNING id, kind, name, position, collapsed, show, sort, max_items
        """;

    // The delete and the clearing are one statement: its foreign-key check runs after both, and the person's other rows are untouched.
    private const string DeleteSectionSql = """
        WITH cleared AS (
            UPDATE messaging.conversation_prefs SET section_id = NULL
            WHERE org_id = $1 AND account_id = $2 AND section_id = $3),
        deleted AS (
            DELETE FROM messaging.sidebar_sections WHERE org_id = $1 AND account_id = $2 AND id = $3 AND kind = 'custom' RETURNING id)
        SELECT count(*)::integer FROM deleted
        """;

    // Rows the clearing left at their defaults go too; bounded by the account's own rows (at most 10,000 memberships).
    private const string DeleteDefaultRowsSql = """
        DELETE FROM messaging.conversation_prefs
        WHERE org_id = $1 AND account_id = $2 AND section_id IS NULL AND NOT starred AND hidden_until_seq IS NULL AND (muted_until IS NULL OR muted_until <= $3)
        """;

    public async Task<PrefsResult?> ApplyPrefsAsync(
        Guid organizationId, Guid accountId, Guid conversationId, PrefsPatch patch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        PrefsResult? result;
        await using (var command = new NpgsqlCommand(ApplyPrefsSql, session.Connection, session.Transaction))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
            command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetStarred });
            command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.Starred });
            command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetHidden });
            command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.Hidden });
            command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetMuted });
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)patch.MutedUntil ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.MutedForever });
            command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetSection });
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)patch.SectionId ?? DBNull.Value });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            result = new PrefsResult(
                new StoredPrefs(
                    reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3), reader.GetBoolean(4)),
                reader.GetInt64(5));
        }

        await using var delete = new NpgsqlCommand(DeleteDefaultSql, session.Connection, session.Transaction);
        delete.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        delete.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        delete.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        delete.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        await delete.ExecuteNonQueryAsync(cancellationToken);
        return result;
    }

    public async Task<IReadOnlyDictionary<Guid, StoredPrefs>> GetPrefsAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken)
    {
        var found = new Dictionary<Guid, StoredPrefs>();
        if (conversationIds.Count == 0)
        {
            return found;
        }

        await using var command = new NpgsqlCommand(GetPrefsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. conversationIds] });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found[reader.GetGuid(0)] = new StoredPrefs(
                reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4), reader.GetBoolean(5));
        }

        return found;
    }

    public async Task<IReadOnlySet<Guid>> GetMutedAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var found = new HashSet<Guid>();
        await using var command = new NpgsqlCommand(GetMutedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. conversationIds] });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetGuid(0));
        }

        return found;
    }

    public async Task LockForPrefsAsync(Guid organizationId, Guid accountId, Guid conversationId, bool lockSections, CancellationToken cancellationToken)
    {
        await using (var lockRow = new NpgsqlCommand(LockConversationSql, session.Connection, session.Transaction))
        {
            lockRow.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            lockRow.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
            await lockRow.ExecuteNonQueryAsync(cancellationToken);
        }

        if (lockSections)
        {
            await LockSectionsAsync(organizationId, accountId, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<Guid>> ListDirectPartnersAsync(Guid organizationId, Guid accountId, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DirectPartnersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetGuid(0));
        }

        return found;
    }

    private async Task LockSectionsAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var locking = new NpgsqlCommand(LockSectionsSql, session.Connection, session.Transaction);
        locking.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        locking.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await locking.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> HasCustomSectionAsync(Guid organizationId, Guid accountId, Guid sectionId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(HasCustomSectionSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = sectionId });
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task<IReadOnlyList<SidebarSection>> ListSectionsAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListSectionsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<SidebarSection>();
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(ReadSection(reader));
        }

        return found;
    }

    public async Task<SidebarSection?> CreateSectionAsync(
        Guid organizationId, Guid accountId, Guid sectionId, string name, double? position, int limit, CancellationToken cancellationToken)
    {
        await LockSectionsAsync(organizationId, accountId, cancellationToken);
        await using var command = new NpgsqlCommand(CreateSectionSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = sectionId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = name });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Double, Value = (object?)position ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        return await ReadOneAsync(command, cancellationToken);
    }

    public async Task<SidebarSection?> UpdateSectionAsync(
        Guid organizationId, Guid accountId, Guid sectionId, SectionPatch patch, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(UpdateCustomSectionSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = sectionId });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetName });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)patch.Name ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetPosition });
        command.Parameters.Add(new NpgsqlParameter<double> { TypedValue = patch.Position });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetCollapsed });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.Collapsed });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetShow });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)patch.Show ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetSort });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)patch.Sort ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetMaxItems });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = (object?)patch.MaxItems ?? DBNull.Value });
        return await ReadOneAsync(command, cancellationToken);
    }

    public async Task<SidebarSection> UpdateBuiltInSectionAsync(
        Guid organizationId, Guid accountId, Guid newId, SidebarSection defaults, SectionPatch patch, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(UpsertBuiltInSectionSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = newId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = defaults.Kind });
        command.Parameters.Add(new NpgsqlParameter<double> { TypedValue = patch.SetPosition ? patch.Position : defaults.Position });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetCollapsed ? patch.Collapsed : defaults.Collapsed });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = patch.SetShow ? patch.Show! : defaults.Show });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = patch.SetSort ? patch.Sort! : defaults.Sort });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = (object?)(patch.SetMaxItems ? patch.MaxItems : defaults.MaxItems) ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetPosition });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetCollapsed });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetShow });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetSort });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetMaxItems });
        return await ReadOneAsync(command, cancellationToken) ?? throw new InvalidOperationException("The upsert of a fixed section returned no row.");
    }

    public async Task<bool> DeleteSectionAsync(Guid organizationId, Guid accountId, Guid sectionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The lock is a statement of its own: a prefs write that checked the section under it is committed before the delete's statement takes its snapshot.
        await LockSectionsAsync(organizationId, accountId, cancellationToken);
        bool deleted;
        await using (var command = new NpgsqlCommand(DeleteSectionSql, session.Connection, session.Transaction))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = sectionId });
            deleted = (int)(await command.ExecuteScalarAsync(cancellationToken))! > 0;
        }

        if (deleted)
        {
            await using var cleanup = new NpgsqlCommand(DeleteDefaultRowsSql, session.Connection, session.Transaction);
            cleanup.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            cleanup.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
            cleanup.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            await cleanup.ExecuteNonQueryAsync(cancellationToken);
        }

        return deleted;
    }

    private static async Task<SidebarSection?> ReadOneAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSection(reader) : null;
    }

    // The API id of a fixed section is its kind; a personal one's is its id.
    private static SidebarSection ReadSection(NpgsqlDataReader reader)
    {
        var kind = reader.GetString(1);
        return new SidebarSection(
            string.Equals(kind, SectionKinds.Custom, StringComparison.Ordinal) ? reader.GetGuid(0).ToString("D") : kind,
            kind, reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetDouble(3), reader.GetBoolean(4), reader.GetString(5), reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetInt32(7));
    }
}
