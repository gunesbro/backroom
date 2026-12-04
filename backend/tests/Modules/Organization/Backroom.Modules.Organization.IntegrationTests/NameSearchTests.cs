using System.Globalization;
using AwesomeAssertions;
using Backroom.Modules.Organization.Infrastructure;

namespace Backroom.Modules.Organization.IntegrationTests;

/// <summary>The folding of the participant name search (docs/contracts/phase-2.md, "Server details (step 17)"): the same under every culture.</summary>
public sealed class NameSearchTests
{
    [Theory]
    [InlineData("İSMAİL", "ismail")]
    [InlineData("Işık", "işik")]
    [InlineData("ışık", "işik")]
    [InlineData("ISPARTA", "isparta")]
    [InlineData("Şahin", "şahin")]
    [InlineData("Anne-Marie", "anne marie")]
    [InlineData("Ayşe YILMAZ", "ayşe yilmaz")]
    public void Fold_TurkishAndInvariantI_BecomeOneLowercaseIUnderEveryCulture(string text, string expected)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "en-US", "tr-TR" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                NameSearch.Fold(text).Should().Be(expected);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void EscapeLike_BackslashPercentAndUnderscore_AreEscaped()
    {
        NameSearch.EscapeLike(@"50%_a\b").Should().Be("50\\%\\_a\\\\b");
    }
}
