using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>
/// The unique key of a DM or an unchanged group DM (<c>conversations.pair_key</c>): the kind and the lower-case hex SHA-256 of the distinct
/// participant account ids, sorted as text and joined by commas. It does not depend on the order the people are named in, and it is a hash, so
/// the column never lists anybody.
/// </summary>
internal static class PairKey
{
    public static string Of(string kind, IEnumerable<Guid> participantAccountIds)
    {
        ArgumentNullException.ThrowIfNull(participantAccountIds);
        var joined = string.Join(
            ',',
            participantAccountIds.Select(id => id.ToString("D", CultureInfo.InvariantCulture)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        return kind + ":" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
    }
}
