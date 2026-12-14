using System.Buffers.Binary;
using System.Buffers.Text;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// The opaque cursor of the Links tab: base64url of a version byte, the creation time of the last link of the page (UTC ticks), its message id and its position in
/// the message, so the next page continues after exactly that row of <c>(created_at DESC, message_id DESC, position ASC)</c>.
/// </summary>
internal static class LinkCursor
{
    private const byte Version = 1;
    private const int PayloadLength = 1 + sizeof(long) + 16 + sizeof(short);

    public static string Encode(DateTimeOffset createdAt, Guid messageId, int position)
    {
        Span<byte> payload = stackalloc byte[PayloadLength];
        payload[0] = Version;
        BinaryPrimitives.WriteInt64BigEndian(payload[1..], createdAt.UtcTicks);
        messageId.TryWriteBytes(payload[(1 + sizeof(long))..(1 + sizeof(long) + 16)], bigEndian: true, out _);
        BinaryPrimitives.WriteInt16BigEndian(payload[(1 + sizeof(long) + 16)..], checked((short)position));
        return Base64Url.EncodeToString(payload);
    }

    public static bool TryDecode(string? cursor, out DateTimeOffset createdAt, out Guid messageId, out int position)
    {
        createdAt = default;
        messageId = default;
        position = 0;
        if (cursor is not { Length: > 0 and <= 64 })
        {
            return false;
        }

        Span<byte> payload = stackalloc byte[PayloadLength];
        int written;
        try
        {
            if (!Base64Url.TryDecodeFromChars(cursor, payload, out written))
            {
                return false;
            }
        }
        catch (FormatException)
        {
            return false;
        }

        if (written != PayloadLength || payload[0] != Version)
        {
            return false;
        }

        var ticks = BinaryPrimitives.ReadInt64BigEndian(payload[1..]);
        var place = BinaryPrimitives.ReadInt16BigEndian(payload[(1 + sizeof(long) + 16)..]);
        if (ticks < 0 || ticks > DateTime.MaxValue.Ticks || place is < 1 or > MessageBlocks.MaxLinks)
        {
            return false;
        }

        createdAt = new DateTimeOffset(ticks, TimeSpan.Zero);
        messageId = new Guid(payload[(1 + sizeof(long))..(1 + sizeof(long) + 16)], bigEndian: true);
        position = place;
        return true;
    }
}
