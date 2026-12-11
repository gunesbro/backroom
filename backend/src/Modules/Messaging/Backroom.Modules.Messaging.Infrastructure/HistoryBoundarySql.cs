using System.Globalization;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// The boundary probe as SQL (docs/contracts/phase-2.md, flow 12, "Visible from and the boundary"): the smallest <c>seq</c> among the first
/// <see cref="ProbeWindow"/> messages at or after the visible-from moment by <c>messages_conversation_created_idx</c> (index-only), else the next number
/// the conversation will hand out (every stored message is hidden). The window, not only the first row, absorbs a <c>created_at</c> order that differs
/// from commit order near the moment (<c>created_at</c> is taken before the commit). Reads then compare <c>seq</c> only.
/// </summary>
internal static class HistoryBoundarySql
{
    /// <summary>The most index entries one probe reads.</summary>
    public const int ProbeWindow = 32;

    /// <summary>
    /// The boundary of the conversation row <paramref name="alias"/> (which must expose <c>id</c> and <c>change_seq</c>) for the visible-from parameter
    /// <c>$<paramref name="parameter"/></c> (a <c>timestamptz</c>; null when nothing is hidden, which gives 0 without running the probe).
    /// </summary>
    /// <param name="guard">An optional condition on the row; where it is false the probe does not run and the boundary is 0 (for a count that has nothing to count).</param>
    public static string VisibleFromSeq(string alias, int parameter, string? guard = null)
    {
        var number = parameter.ToString(CultureInfo.InvariantCulture);
        return string.Concat(
            "(CASE WHEN $", number, "::timestamptz IS NULL", guard is null ? string.Empty : " OR NOT (" + guard + ")", " THEN 0::bigint ELSE COALESCE((SELECT min(v.seq) FROM (SELECT vm.seq FROM messaging.messages vm WHERE vm.conversation_id = ",
            alias, ".id AND vm.created_at >= $", number, " ORDER BY vm.created_at LIMIT ", ProbeWindow.ToString(CultureInfo.InvariantCulture), ") AS v), ",
            alias, ".change_seq + 1) END)");
    }

    /// <summary>
    /// A lateral join named <c>bnd</c> for the row <paramref name="rowAlias"/> (which exposes the conversation's <c>id</c>): <c>bnd.vfs</c> is the boundary and
    /// <c>bnd.count_from</c> the number unread counts start after, <c>GREATEST(<paramref name="readSeq"/>, vfs − 1)</c> (docs/contracts/phase-2.md, flow 12,
    /// "Unread counts"). One primary-key probe of the conversation and the probe itself, once per row. The <c>LIMIT</c> keeps the planner from pulling the
    /// subquery up, so both are plain columns that row-level security lets into the index condition of a count (as the read position is).
    /// </summary>
    /// <remarks>Without a limit (<paramref name="limited"/> false) the same names come from a trivial subquery the planner folds away: no probe and no extra read.</remarks>
    /// <remarks>A <paramref name="guard"/> (for example "the newest message is past the read position") skips the probe where the row has nothing to count; only for
    /// statements that use <c>bnd</c> for the count alone.</remarks>
    public static string BoundLateral(string rowAlias, string readSeq, int parameter, bool limited = true, string? guard = null) => !limited
        ? string.Concat("\n CROSS JOIN LATERAL (SELECT 0::bigint AS vfs, ", readSeq, " AS count_from) AS bnd")
        : string.Concat(
        "\n CROSS JOIN LATERAL (SELECT v.vfs, GREATEST(", readSeq, ", v.vfs - 1) AS count_from FROM (SELECT ", VisibleFromSeq("bc", parameter, guard),
        " AS vfs FROM messaging.conversations bc WHERE bc.id = ", rowAlias, ".id) AS v LIMIT 1) AS bnd");

    /// <summary>One conversation (the window written out: <see cref="ProbeWindow"/>): the boundary, the earliest creation time the probe saw and whether any message lies below the boundary.</summary>
    public const string Probe = """
        SELECT COALESCE(b.seq, c.change_seq + 1), b.first_at,
            EXISTS (SELECT 1 FROM messaging.messages h WHERE h.conversation_id = c.id AND h.seq < COALESCE(b.seq, c.change_seq + 1))
        FROM messaging.conversations c
        CROSS JOIN LATERAL (
            SELECT min(v.seq) AS seq, min(v.created_at) AS first_at
            FROM (SELECT vm.seq, vm.created_at FROM messaging.messages vm WHERE vm.conversation_id = c.id AND vm.created_at >= $2 ORDER BY vm.created_at LIMIT 32) AS v) AS b
        WHERE c.id = $1
        """;
}
