using Npgsql;
using NpgsqlTypes;
using Backroom.Modules.Messaging.Application.Saved;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// A person's saved messages (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"). The list reuses the message page's columns and
/// joins, so a saved message reads exactly like any other and costs no second statement; every statement names the account.
/// </summary>
internal sealed partial class MessageStore : ISavedStore
{
    // The per-person lock makes the count and the insert one step for concurrent saves (a statement's snapshot is taken at its start, so the lock is a
    // statement of its own, before the one that counts).
    private const string LockSavedSql = "SELECT pg_advisory_xact_lock(hashtextextended('saved:' || $1::text || ':' || $2::text, 18))";

    // $1 org, $2 account, $3 message, $4 now, $5 reminder time, $6 whether the reminder is set (null clears it), $7 the limit. "msg" is the live message,
    // "mine" the existing row, "total" the person's count (a key prefix of the primary key, at most the limit). A new row needs room; an existing one is
    // updated. 0 saved, 1 the message is gone, 2 limit reached; then whether a row existed, its pending reminder before, and after.
    internal const string SaveSql = """
        WITH msg AS (SELECT 1 FROM messaging.messages WHERE id = $3 AND deleted_at IS NULL FOR SHARE),
        mine AS (SELECT remind_at, reminded_at FROM messaging.saved_items WHERE org_id = $1 AND account_id = $2 AND message_id = $3),
        total AS (SELECT count(*)::int AS n FROM messaging.saved_items WHERE org_id = $1 AND account_id = $2),
        up AS (
            INSERT INTO messaging.saved_items (org_id, account_id, message_id, remind_at, reminded_at, created_at)
            SELECT $1, $2, $3, CASE WHEN $6 THEN $5 END, NULL, $4
            WHERE EXISTS (SELECT 1 FROM msg) AND (EXISTS (SELECT 1 FROM mine) OR (SELECT n FROM total) < $7)
            ON CONFLICT (org_id, account_id, message_id) DO UPDATE SET
                remind_at = CASE WHEN $6 THEN $5 ELSE messaging.saved_items.remind_at END,
                reminded_at = CASE WHEN $6 THEN NULL ELSE messaging.saved_items.reminded_at END
            RETURNING remind_at, reminded_at)
        SELECT CASE WHEN EXISTS (SELECT 1 FROM up) THEN 0 WHEN NOT EXISTS (SELECT 1 FROM msg) THEN 1 ELSE 2 END,
               EXISTS (SELECT 1 FROM mine),
               (SELECT CASE WHEN reminded_at IS NULL THEN remind_at END FROM mine),
               (SELECT CASE WHEN reminded_at IS NULL THEN remind_at END FROM up)
        """;

    private const string RemoveSavedSql = "DELETE FROM messaging.saved_items WHERE org_id = $1 AND account_id = $2 AND message_id = ANY($3)";

    // The primary key (org_id, account_id, message_id) serves the array of message ids and the account.
    private const string GetSavedSql = """
        SELECT message_id, CASE WHEN reminded_at IS NULL THEN remind_at END
        FROM messaging.saved_items
        WHERE org_id = $1 AND account_id = $2 AND message_id = ANY($3)
        """;

    // The saved list: the same columns and joins as a message page, one statement. The reader's access is the one every read applies (a public channel,
    // or an open membership of the conversation; a thread by its parent's), checked per row of the page in the same statement, so a message the person
    // cannot read now is left out and costs no extra statement; a deleted message too. The membership is a join by its primary key (conversation, account),
    // so every row of the page costs one probe and the planner cannot turn the access check into a scan. $1 org, $2 account, $3 and $4 the keyset, $5 the limit.
    private const string SavedFrom = $"""
        FROM messaging.saved_items s
        JOIN messaging.messages m ON m.id = s.message_id
        JOIN messaging.conversations c ON c.org_id = m.org_id AND c.id = m.conversation_id
        LEFT JOIN messaging.conversations p ON p.org_id = c.org_id AND p.id = c.parent_conversation_id
        LEFT JOIN messaging.conversation_members cm
            ON cm.conversation_id = COALESCE(p.id, c.id) AND cm.account_id = $2 AND cm.org_id = s.org_id AND cm.left_at IS NULL
        {QuoteJoin}
        {PinJoin}
        {FollowJoin}$2
        {BroadcastRootJoin}
        WHERE s.org_id = $1 AND s.account_id = $2 AND m.deleted_at IS NULL
          AND (c.kind <> 'thread' OR p.id IS NOT NULL)
          AND (COALESCE(p.kind, c.kind) = 'public_channel' OR cm.account_id IS NOT NULL)
        """;

    private const string SavedColumns = $"{Columns}, s.created_at, CASE WHEN s.reminded_at IS NULL THEN s.remind_at END, COALESCE(p.id, c.id), CASE WHEN p.id IS NOT NULL THEN c.id END, false AS quote_hidden";

    // saved_items_list_idx, newest saved first.
    internal const string ListSavedSql = $"""
        SELECT {SavedColumns}
        {SavedFrom}
          AND (s.created_at, s.message_id) < ($3, $4)
        ORDER BY s.created_at DESC, s.message_id DESC
        LIMIT $5
        """;

    // saved_items_reminders_idx (partial), soonest reminder first.
    internal const string ListRemindersSql = $"""
        SELECT {SavedColumns}
        {SavedFrom}
          AND s.remind_at IS NOT NULL AND s.reminded_at IS NULL AND (s.remind_at, s.message_id) > ($3, $4)
        ORDER BY s.remind_at, s.message_id
        LIMIT $5
        """;

    // The same lists under a plan limit ($6, the visible-from moment; docs/contracts/phase-2.md, flow 12): a saved message the plan hides is left out (and a
    // reminder on it with it), by seq in the same statement, and a quote it shows of a hidden message is marked (quote_hidden: a quote is always of the same
    // conversation). The boundary is the message's own conversation's (a thread reply by its thread's time), probed once per distinct conversation of the
    // person's saved items (`bounds`, at most 5,000 items by the saved cap) before the walk, so a walk past many hidden items probes nothing more. The
    // boundaries are one jsonb object keyed by conversation id, so each row walked looks its own up by key (a join to a set of rows here is planned as a
    // nested loop that rescans every conversation for each row walked); a conversation missing from it compares as NULL, which hides the row.
    private static readonly string s_savedBounds = """
        WITH bounds AS MATERIALIZED (
            SELECT jsonb_object_agg(bc.id::text,
        """ + HistoryBoundarySql.VisibleFromSeq("bc", 6) + """
        ) AS map
            FROM messaging.conversations bc
            WHERE bc.id IN (
                SELECT DISTINCT (SELECT sm.conversation_id FROM messaging.messages sm WHERE sm.id = si.message_id)
                FROM messaging.saved_items si
                WHERE si.org_id = $1 AND si.account_id = $2))

        """;

    internal static readonly string ListSavedLimitedSql = Limited(ListSavedSql);

    internal static readonly string ListRemindersLimitedSql = Limited(ListRemindersSql);

    private static string Limited(string statement)
    {
        const string Where = "WHERE s.org_id = $1 AND s.account_id = $2 AND m.deleted_at IS NULL";
        const string QuoteHidden = "false AS quote_hidden";
        const string VisibleFromSeq = "(bnd.map ->> c.id::text)::bigint";
        return statement.Contains(Where, StringComparison.Ordinal) && statement.Contains(QuoteHidden, StringComparison.Ordinal)
            ? s_savedBounds + statement
                .Replace(Where, "CROSS JOIN bounds bnd\n" + Where + " AND m.seq >= " + VisibleFromSeq, StringComparison.Ordinal)
                .Replace(QuoteHidden, "COALESCE(q.seq < " + VisibleFromSeq + ", false) AS quote_hidden", StringComparison.Ordinal)
            : throw new InvalidOperationException("The saved list statement has changed; update the plan-limit variant.");
    }

    private const string HasFiredSql = """
        SELECT 1 FROM messaging.saved_items
        WHERE org_id = $1 AND account_id = $2 AND message_id = $3 AND remind_at IS NOT NULL AND reminded_at = $4
        """;

    // Only the claim of this event (reminded_at exactly its time): one set or claimed again since is left alone.
    private const string DropFiredSql = """
        UPDATE messaging.saved_items SET remind_at = NULL, reminded_at = NULL
        WHERE org_id = $1 AND account_id = $2 AND message_id = $3 AND reminded_at = $4
        """;

    public async Task LockAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LockSavedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<SavedWriteResult> SaveAsync(
        Guid organizationId, Guid accountId, Guid messageId, DateTimeOffset now, bool setReminder, DateTimeOffset? remindAt, int limit,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SaveSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = remindAt is { } at ? at : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = setReminder });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var outcome = (SavedWrite)reader.GetInt32(0);
        var existed = reader.GetBoolean(1);
        DateTimeOffset? before = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2);
        DateTimeOffset? after = reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3);
        return new SavedWriteResult(outcome, outcome == SavedWrite.Saved && (!existed || before != after), after);
    }

    public async Task<bool> RemoveAsync(Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RemoveSavedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. messageIds] });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyDictionary<Guid, DateTimeOffset?>> GetAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(GetSavedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. messageIds] });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new Dictionary<Guid, DateTimeOffset?>();
        while (await reader.ReadAsync(cancellationToken))
        {
            found[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1);
        }

        return found;
    }

    public async Task<IReadOnlyList<SavedItem>> ListAsync(
        Guid organizationId, Guid accountId, bool reminders, DateTimeOffset cursorAt, Guid cursorId, int count, DateTimeOffset? visibleFrom, CancellationToken cancellationToken)
    {
        var sql = visibleFrom is null ? (reminders ? ListRemindersSql : ListSavedSql) : (reminders ? ListRemindersLimitedSql : ListSavedLimitedSql);
#pragma warning disable CA2100 // One of the four fixed statements above.
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = cursorAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = cursorId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        if (visibleFrom is { } from)
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = from });
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<SavedItem>(Math.Min(count, 101));
        while (await reader.ReadAsync(cancellationToken))
        {
            var entry = Read(reader);
            var savedAt = reader.GetFieldValue<DateTimeOffset>(29);
            DateTimeOffset? remindAt = reader.IsDBNull(30) ? null : reader.GetFieldValue<DateTimeOffset>(30);
            Guid? threadId = reader.IsDBNull(32) ? null : reader.GetGuid(32);
            // A message of the list carries its own saved state: the page needs no second statement for it.
            // A quote of a message the plan hides shows as deleted (docs/contracts/phase-2.md, flow 12), from the same statement.
            if (reader.GetBoolean(33) && entry.ReplyTo is { } quote)
            {
                entry = entry with { ReplyTo = MessageQuote.OfDeleted(quote.MessageId) };
            }

            items.Add(new SavedItem(entry with { Saved = new SavedState(remindAt) }, reader.GetGuid(31), threadId, savedAt, remindAt));
        }

        return items;
    }

    public async Task<bool> HasFiredReminderAsync(Guid organizationId, Guid accountId, Guid messageId, DateTimeOffset claimedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(HasFiredSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = claimedAt });
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task DropFiredReminderAsync(Guid organizationId, Guid accountId, Guid messageId, DateTimeOffset claimedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DropFiredSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = claimedAt });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
