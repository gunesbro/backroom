using Npgsql;
using NpgsqlTypes;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Scheduled;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// A person's scheduled messages (docs/contracts/phase-2.md, "Server details (step 18)"), under row-level security; every statement names the organization and,
/// for the author's operations, the account. Statements run on the primary key <c>(org_id, id)</c> or <c>scheduled_messages_account_idx</c>
/// (<c>(org_id, account_id, send_at, id)</c>); every list is bounded by its limit. Content is read only to answer its author or to send it as the author.
/// </summary>
internal sealed class ScheduledStore(DatabaseSession session) : IScheduledStore
{
    private const string Columns =
        "id, account_id, conversation_id, thread_root_message_id, reply_to_message_id, also_send_to_channel, text, blocks::text, send_at, status, failure_code, failed_at, created_at, updated_at, claimed_until";

    private const string LockPersonSql = "SELECT pg_advisory_xact_lock(hashtextextended('scheduled:' || $1::text || ':' || $2::text, 18))";

    // $12 is the pending limit, $13 the limit of all drafts (pending and failed); both counts are bounded by their limits, the first through the partial index of
    // pending rows, the second through the account index (at most $13 rows are read), under the caller's person lock.
    private const string AddSql = """
        INSERT INTO messaging.scheduled_messages
            (org_id, id, account_id, conversation_id, thread_root_message_id, reply_to_message_id, also_send_to_channel, text, blocks, send_at, status, created_at, updated_at)
        SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, 'pending', $11, $11
        WHERE (SELECT count(*) FROM (
                SELECT 1 FROM messaging.scheduled_messages s WHERE s.org_id = $1 AND s.account_id = $3 AND s.status = 'pending' LIMIT $12) pending) < $12
          AND (SELECT count(*) FROM (
                SELECT 1 FROM messaging.scheduled_messages s WHERE s.org_id = $1 AND s.account_id = $3 LIMIT $13) total) < $13
        """;

    private const string ListSql = $"""
        SELECT {Columns} FROM messaging.scheduled_messages
        WHERE org_id = $1 AND account_id = $2 AND (send_at, id) > ($3, $4)
        ORDER BY send_at, id
        LIMIT $5
        """;

    private const string GetSql = $"SELECT {Columns} FROM messaging.scheduled_messages WHERE org_id = $1 AND account_id = $2 AND id = $3";

    private const string GetForUpdateSql = GetSql + " FOR UPDATE";

    private const string LockForDispatchSql = $"SELECT {Columns} FROM messaging.scheduled_messages WHERE org_id = $1 AND id = $2 FOR UPDATE";

    // $4: the content changes ($5 text, $6 blocks, one of them null); $7: the time changes ($8), which makes the row pending again and clears failure and claim.
    private const string UpdateSql = $"""
        UPDATE messaging.scheduled_messages SET
            text = CASE WHEN $4 THEN $5 ELSE text END,
            blocks = CASE WHEN $4 THEN $6 ELSE blocks END,
            send_at = CASE WHEN $7 THEN $8 ELSE send_at END,
            status = CASE WHEN $7 THEN 'pending' ELSE status END,
            failure_code = CASE WHEN $7 THEN NULL ELSE failure_code END,
            failed_at = CASE WHEN $7 THEN NULL ELSE failed_at END,
            claimed_until = CASE WHEN $7 THEN NULL ELSE claimed_until END,
            attempts = CASE WHEN $7 THEN 0 ELSE attempts END,
            updated_at = $9
        WHERE org_id = $1 AND account_id = $2 AND id = $3
        RETURNING {Columns}
        """;

    private const string CountPendingSql = """
        SELECT count(*)::integer FROM (
            SELECT 1 FROM messaging.scheduled_messages WHERE org_id = $1 AND account_id = $2 AND status = 'pending' LIMIT $3) pending
        """;

    private const string DeleteSql = "DELETE FROM messaging.scheduled_messages WHERE org_id = $1 AND id = $2";

    private const string DeleteOwnSql = "DELETE FROM messaging.scheduled_messages WHERE org_id = $1 AND account_id = $2 AND id = $3";

    private const string DeleteAllOfAccountSql = "DELETE FROM messaging.scheduled_messages WHERE org_id = $1 AND account_id = $2";

    private const string MarkFailedSql = """
        UPDATE messaging.scheduled_messages
        SET status = 'failed', failure_code = $3, failed_at = $4, claimed_until = NULL, updated_at = $4
        WHERE org_id = $1 AND id = $2
        """;

    private const string ReleaseClaimSql = "UPDATE messaging.scheduled_messages SET claimed_until = NULL, attempts = 0 WHERE org_id = $1 AND id = $2";

    public async Task LockPersonAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LockPersonSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> AddAsync(NewScheduledMessage row, int pendingLimit, int totalLimit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        await using var command = new NpgsqlCommand(AddSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.OrgId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.Id });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.AccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.ConversationId });
        command.Parameters.Add(Uuid(row.ThreadRootMessageId));
        command.Parameters.Add(Uuid(row.ReplyToMessageId));
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = row.AlsoSendToChannel });
        command.Parameters.Add(Text(row.Text));
        command.Parameters.Add(Json(row.BlocksJson));
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = row.SendAt });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = row.CreatedAt });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = pendingLimit });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = totalLimit });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<ScheduledEntry>> ListAsync(
        Guid organizationId, Guid accountId, DateTimeOffset afterSendAt, Guid afterId, int count, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = afterSendAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = afterId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        return await ReadAsync(command, cancellationToken);
    }

    public async Task<ScheduledEntry?> GetAsync(Guid organizationId, Guid accountId, Guid id, bool forUpdate, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // One of two constant statements.
        await using var command = new NpgsqlCommand(forUpdate ? GetForUpdateSql : GetSql, session.Connection, session.Transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return (await ReadAsync(command, cancellationToken)).FirstOrDefault();
    }

    public async Task<ScheduledEntry?> LockForDispatchAsync(Guid organizationId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LockForDispatchSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return (await ReadAsync(command, cancellationToken)).FirstOrDefault();
    }

    public async Task<ScheduledEntry?> UpdateAsync(
        Guid organizationId, Guid accountId, Guid id, ScheduledPatch patch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patch);
        await using var command = new NpgsqlCommand(UpdateSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetContent });
        command.Parameters.Add(Text(patch.Text));
        command.Parameters.Add(Json(patch.BlocksJson));
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = patch.SetSendAt });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = patch.SendAt == default ? now : patch.SendAt });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        return (await ReadAsync(command, cancellationToken)).FirstOrDefault();
    }

    public async Task<int> CountPendingAsync(Guid organizationId, Guid accountId, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CountPendingSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> DeleteAsync(Guid organizationId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DeleteSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> DeleteOwnAsync(Guid organizationId, Guid accountId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DeleteOwnSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task DeleteAllOfAccountAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DeleteAllOfAccountSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkFailedAsync(Guid organizationId, Guid id, string failureCode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(MarkFailedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = failureCode });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ReleaseClaimAsync(Guid organizationId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReleaseClaimSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task SaveAsync(string name, CancellationToken cancellationToken) => session.Transaction.SaveAsync(name, cancellationToken);

    public Task RollbackToAsync(string name, CancellationToken cancellationToken) => session.Transaction.RollbackAsync(name, cancellationToken);

    private static NpgsqlParameter Uuid(Guid? value) => new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Text(string? value) => new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Json(string? value) => new() { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = (object?)value ?? DBNull.Value };

    private static async Task<List<ScheduledEntry>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var found = new List<ScheduledEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new ScheduledEntry(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetGuid(3),
                await reader.IsDBNullAsync(4, cancellationToken) ? null : reader.GetGuid(4),
                reader.GetBoolean(5),
                await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetString(6),
                await reader.IsDBNullAsync(7, cancellationToken) ? null : reader.GetString(7),
                reader.GetFieldValue<DateTimeOffset>(8),
                reader.GetString(9),
                await reader.IsDBNullAsync(10, cancellationToken) ? null : reader.GetString(10),
                await reader.IsDBNullAsync(11, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(11),
                reader.GetFieldValue<DateTimeOffset>(12),
                reader.GetFieldValue<DateTimeOffset>(13),
                await reader.IsDBNullAsync(14, cancellationToken) ? null : reader.GetFieldValue<DateTimeOffset>(14)));
        }

        return found;
    }
}
