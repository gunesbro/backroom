using AwesomeAssertions;
using Backroom.Modules.Files.Application.Uploads;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>The stored <c>Content-Disposition</c> built from a file name (no containers).</summary>
public sealed class DownloadDispositionTests
{
    [Theory]
    [InlineData("report.pdf", "attachment; filename=\"report.pdf\"; filename*=UTF-8''report.pdf")]
    [InlineData("Quarterly report (final).pdf", "attachment; filename=\"Quarterly report (final).pdf\"; filename*=UTF-8''Quarterly%20report%20%28final%29.pdf")]
    [InlineData("İstanbul çalışma şeması ığüö.txt", "attachment; filename=\"Istanbul calisma semasi iguo.txt\"; filename*=UTF-8''%C4%B0stanbul%20%C3%A7al%C4%B1%C5%9Fma%20%C5%9Femas%C4%B1%20%C4%B1%C4%9F%C3%BC%C3%B6.txt")]
    public void For_WithOrdinaryNames_GivesAFallbackAndTheEncodedName(string name, string expected) =>
        DownloadDisposition.For(name).Should().Be(expected);

    [Fact]
    public void For_WithQuotesBackslashesAndSemicolons_CannotLeaveTheQuotedValue()
    {
        var header = DownloadDisposition.For("a\"b\\c;d=e%f.txt");

        header.Should().Be("attachment; filename=\"a_b_c_d_e_f.txt\"; filename*=UTF-8''a%22b%5Cc%3Bd%3De%25f.txt");
    }

    [Theory]
    [InlineData("line\r\nSet-Cookie: x=1.txt")]
    [InlineData("tab\there\u0000nul.txt")]
    [InlineData("bidi ‮gpj.exe")]
    [InlineData("zero​width⁦isolate.txt")]
    [InlineData("😀 emoji 👨‍👩‍👧.png")]
    public void For_WithControlBidiAndEmojiCharacters_IsPureAsciiWithoutControls(string name)
    {
        var header = DownloadDisposition.For(name);

        header.Should().MatchRegex("^[\\x20-\\x7E]+$");
        header.Should().NotContain("\r").And.NotContain("\n");
        header.Count(character => character == '"').Should().Be(2, "only the two quotes around the fallback");
        header.Count(character => character == ';').Should().Be(2, "the separators the header itself needs");
    }

    [Fact]
    public void For_With255CharacterNames_StaysBounded()
    {
        var ascii = DownloadDisposition.For(new string('a', 251) + ".txt");
        var emoji = DownloadDisposition.For(string.Concat(Enumerable.Repeat("😀", 255)));

        ascii.Length.Should().BeLessThan(600);
        emoji.Length.Should().BeLessThan(255 * 12 + 255 + 100, "four bytes a character, three characters a byte, plus the fallback");
        emoji.Should().MatchRegex("^[\\x20-\\x7E]+$");
    }
}
