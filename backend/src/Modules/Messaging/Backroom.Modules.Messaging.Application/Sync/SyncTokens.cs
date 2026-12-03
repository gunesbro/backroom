using System.Buffers.Binary;
using System.Buffers.Text;

namespace Backroom.Modules.Messaging.Application.Sync;

/// <summary>
/// The opaque strings of sync (docs/contracts/phase-2.md, "Server details (step 14)"): the cursor a client stores (base64url of a type byte,
/// the cell epoch and the feed <c>seq</c>, at most 64 characters) and the page tokens of the delta and of the snapshot (at most 128 characters).
/// The first byte tells the three apart, so a token of one kind is never accepted as another.
/// </summary>
internal static class SyncTokens
{
    public const int MaxCursorLength = 64;
    public const int MaxTokenLength = 128;

    private const byte CursorType = 1;
    private const byte DeltaType = 2;
    private const byte SnapshotType = 3;

    private const int CursorBytes = 1 + sizeof(long) + sizeof(long);
    private const int DeltaBytes = 1 + sizeof(long) + 1 + sizeof(long) + 16;
    private const int SnapshotBytes = 1 + sizeof(long) + sizeof(long) + 16;

    public static string EncodeCursor(long epoch, long feedSeq)
    {
        Span<byte> payload = stackalloc byte[CursorBytes];
        payload[0] = CursorType;
        BinaryPrimitives.WriteInt64BigEndian(payload[1..], epoch);
        BinaryPrimitives.WriteInt64BigEndian(payload[(1 + sizeof(long))..], feedSeq);
        return Base64Url.EncodeToString(payload);
    }

    public static string Encode(DeltaToken token)
    {
        Span<byte> payload = stackalloc byte[DeltaBytes];
        payload[0] = DeltaType;
        BinaryPrimitives.WriteInt64BigEndian(payload[1..], token.Epoch);
        payload[1 + sizeof(long)] = token.InConversations ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt64BigEndian(payload[(2 + sizeof(long))..], token.FeedSeq);
        token.AfterConversationId.TryWriteBytes(payload[(2 + (2 * sizeof(long)))..], bigEndian: true, out _);
        return Base64Url.EncodeToString(payload);
    }

    public static string Encode(SnapshotToken token)
    {
        Span<byte> payload = stackalloc byte[SnapshotBytes];
        payload[0] = SnapshotType;
        BinaryPrimitives.WriteInt64BigEndian(payload[1..], token.Epoch);
        BinaryPrimitives.WriteInt64BigEndian(payload[(1 + sizeof(long))..], token.CursorSeq);
        token.AfterConversationId.TryWriteBytes(payload[(1 + (2 * sizeof(long)))..], bigEndian: true, out _);
        return Base64Url.EncodeToString(payload);
    }

    /// <summary>A cursor (<paramref name="delta"/> <see langword="null"/>) or a delta page token, as <c>since</c> takes them.</summary>
    public static bool TryDecodeSince(string? value, out long epoch, out long feedSeq, out DeltaToken? delta)
    {
        epoch = 0;
        feedSeq = 0;
        delta = null;
        if (!TryDecode(value, MaxTokenLength, out var payload, out var length))
        {
            return false;
        }

        switch (payload[0])
        {
            case CursorType when length == CursorBytes && value!.Length <= MaxCursorLength:
                epoch = BinaryPrimitives.ReadInt64BigEndian(payload[1..]);
                feedSeq = BinaryPrimitives.ReadInt64BigEndian(payload[(1 + sizeof(long))..]);
                return epoch >= 0 && feedSeq >= 0;
            case DeltaType when length == DeltaBytes && payload[1 + sizeof(long)] <= 1:
                var token = new DeltaToken(
                    BinaryPrimitives.ReadInt64BigEndian(payload[1..]),
                    payload[1 + sizeof(long)] == 1,
                    BinaryPrimitives.ReadInt64BigEndian(payload[(2 + sizeof(long))..]),
                    new Guid(payload.Slice(2 + (2 * sizeof(long)), 16), bigEndian: true));
                if (token.Epoch < 0 || token.FeedSeq < 0)
                {
                    return false;
                }

                epoch = token.Epoch;
                feedSeq = token.FeedSeq;
                delta = token;
                return true;
            default:
                return false;
        }
    }

    public static bool TryDecodeSnapshot(string? value, out SnapshotToken token)
    {
        token = default;
        if (!TryDecode(value, MaxTokenLength, out var payload, out var length) || payload[0] != SnapshotType || length != SnapshotBytes)
        {
            return false;
        }

        token = new SnapshotToken(
            BinaryPrimitives.ReadInt64BigEndian(payload[1..]),
            BinaryPrimitives.ReadInt64BigEndian(payload[(1 + sizeof(long))..]),
            new Guid(payload.Slice(1 + (2 * sizeof(long)), 16), bigEndian: true));
        return token.Epoch >= 0 && token.CursorSeq >= 0;
    }

    private static bool TryDecode(string? value, int maxLength, out ReadOnlySpan<byte> payload, out int length)
    {
        payload = default;
        length = 0;
        if (value is not { Length: > 0 } || value.Length > maxLength)
        {
            return false;
        }

        var buffer = new byte[96];
        try
        {
            if (!Base64Url.TryDecodeFromChars(value, buffer, out length))
            {
                return false;
            }
        }
        catch (FormatException)
        {
            return false;
        }

        payload = buffer.AsSpan(0, length);
        return length > 0;
    }
}

/// <summary>Where a delta walk continues: the feed after <see cref="FeedSeq"/> (the last scanned number), or, once the feed is read, the conversations after <see cref="AfterConversationId"/> with <see cref="FeedSeq"/> as the final cursor.</summary>
internal readonly record struct DeltaToken(long Epoch, bool InConversations, long FeedSeq, Guid AfterConversationId);

/// <summary>Where a snapshot continues: after <see cref="AfterConversationId"/>, consistent with the feed position <see cref="CursorSeq"/>.</summary>
internal readonly record struct SnapshotToken(long Epoch, long CursorSeq, Guid AfterConversationId);
