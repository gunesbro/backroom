using AwesomeAssertions;
using Backroom.Modules.Files.Application.Tabs;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>The Files tab's filter and cursor parsing (docs/contracts/phase-2.md, "Server details (step 25, tabs)"): exact names only, opaque cursors that round-trip and nothing else.</summary>
public sealed class ConversationFilesParsingTests
{
    [Theory]
    [InlineData("document", FileKind.Document)]
    [InlineData("image", FileKind.Image)]
    [InlineData("spreadsheet", FileKind.Spreadsheet)]
    [InlineData("archive", FileKind.Archive)]
    [InlineData("other", FileKind.Other)]
    public void TryParse_OfAKindName_ReturnsTheKind(string name, FileKind expected)
    {
        FileKindNames.TryParse(name, out var kind).Should().BeTrue();
        kind.Should().Be(expected);
        FileKindNames.Of(kind).Should().Be(name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Image")]
    [InlineData("IMAGE")]
    [InlineData(" image")]
    [InlineData("image ")]
    [InlineData("imagе")] // a Cyrillic e
    [InlineData("0")]
    [InlineData("Document,image")]
    public void TryParse_OfAnythingElse_IsRefused(string? name) =>
        FileKindNames.TryParse(name, out _).Should().BeFalse();

    [Fact]
    public void Decode_OfAnEncodedCursor_ReturnsTheSameRow()
    {
        var at = new DateTimeOffset(2026, 12, 12, 10, 30, 15, TimeSpan.Zero).AddTicks(1234);
        var id = Guid.CreateVersion7();

        FileTabCursor.TryDecode(FileTabCursor.Encode(at, id), out var decodedAt, out var decodedId).Should().BeTrue();

        (decodedAt, decodedId).Should().Be((at, id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("AAAA")]
    [InlineData("!!!!")]
    public void Decode_OfAnythingElse_IsRefused(string? cursor) =>
        FileTabCursor.TryDecode(cursor, out _, out _).Should().BeFalse();

    [Fact]
    public void Decode_OfAnOverlongCursor_IsRefused() =>
        FileTabCursor.TryDecode(new string('A', 65), out _, out _).Should().BeFalse();
}
