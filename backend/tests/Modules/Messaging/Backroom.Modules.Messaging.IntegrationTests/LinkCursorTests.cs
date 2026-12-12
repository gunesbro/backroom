using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>The Links tab's opaque cursor (docs/contracts/phase-2.md, "Server details (step 25, tabs)"): it round-trips, and everything else is refused without an exception.</summary>
public sealed class LinkCursorTests
{
    [Fact]
    public void Decode_OfAnEncodedCursor_ReturnsTheSameRow()
    {
        var at = new DateTimeOffset(2026, 12, 12, 10, 30, 15, TimeSpan.Zero).AddTicks(1234);
        var id = Guid.CreateVersion7();

        var cursor = LinkCursor.Encode(at, id, 7);

        LinkCursor.TryDecode(cursor, out var decodedAt, out var decodedId, out var position).Should().BeTrue();
        (decodedAt, decodedId, position).Should().Be((at, id, 7));
        cursor.Should().MatchRegex("^[A-Za-z0-9_-]+$", "base64url, safe in a query string");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a cursor")]
    [InlineData("AAAA")]
    [InlineData("!!!!")]
    public void Decode_OfAnythingElse_IsRefused(string? cursor) =>
        LinkCursor.TryDecode(cursor, out _, out _, out _).Should().BeFalse();

    [Fact]
    public void Decode_OfAnOverlongCursor_IsRefused() =>
        LinkCursor.TryDecode(new string('A', 65), out _, out _, out _).Should().BeFalse();

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(51)]
    public void Decode_OfAPositionOutsideOneToFifty_IsRefused(int position)
    {
        var cursor = LinkCursor.Encode(DateTimeOffset.UtcNow, Guid.NewGuid(), 1);
        var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(cursor);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(bytes.Length - 2), (short)position);

        LinkCursor.TryDecode(System.Buffers.Text.Base64Url.EncodeToString(bytes), out _, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Decode_OfACursorOfAnotherList_IsRefused()
    {
        var conversationListCursor = Backroom.Modules.Messaging.Application.Conversations.ConversationCursor.Encode(DateTimeOffset.UtcNow, Guid.NewGuid());

        LinkCursor.TryDecode(conversationListCursor, out _, out _, out _).Should().BeFalse();
    }
}
