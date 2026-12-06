using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace MMCA.Common.UI.Web.Tests.Pwa;

/// <summary>
/// The static offline page the service worker serves when a navigation cannot reach the network. It
/// cannot know the visitor's culture (no script, no request), so it carries both framework languages:
/// an English block and a <c>lang="es"</c> Spanish block. It must stay self-contained and CSP-safe: no
/// script of any kind and nothing loaded from elsewhere, because it is served from the worker's cache
/// while offline.
/// </summary>
public sealed partial class OfflinePageTests
{
    private static readonly Lazy<string> Html = new(() => File.ReadAllText(OfflinePagePath()));

    [Fact]
    public void ThePage_IsEnglishByDefault_WithTheEnglishMessage()
    {
        Html.Value.Should().Contain("<html lang=\"en\">");
        Html.Value.Should().Contain("<h1>You are offline</h1>");
        Html.Value.Should().Contain("<a href=\"\">Try again</a>");
    }

    [Fact]
    public void ThePage_CarriesASpanishBlock_MarkedAsSpanish()
    {
        var spanish = SpanishBlock.Match(Html.Value);

        spanish.Success.Should().BeTrue("the Spanish text sits in its own lang=\"es\" block so a screen reader switches voice");
        spanish.Value.Should().Contain("Sin conexi&oacute;n");
        spanish.Value.Should().Contain("Compruebe su red e int&eacute;ntelo de nuevo.");
        spanish.Value.Should().Contain("<a href=\"\">Reintentar</a>");
    }

    [Fact]
    public void ThePage_IsSelfContained_AndCarriesNoScript()
    {
        Html.Value.Should().NotContainEquivalentOf("<script", "the host CSP allows no inline script");
        Html.Value.Should().NotContainEquivalentOf("javascript:");
        InlineEventHandler.IsMatch(Html.Value).Should().BeFalse("an inline event handler is script too");
        Html.Value.Should().NotContainEquivalentOf("<link", "offline, the page can load nothing else");
        Html.Value.Should().NotContainEquivalentOf(" src=");
        Html.Value.Should().NotContainEquivalentOf("url(");
    }

    [Fact]
    public void ThePage_IsPlainAscii_WithAccentsAsEntities() =>
        Html.Value.Should().MatchRegex("^[\\x00-\\x7F]*$", "accented letters are written as HTML entities, so no byte depends on the served charset");

    private static string OfflinePagePath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "MMCA.Common.slnx")))
            {
                return Path.Combine(directory.FullName, "Source", "Presentation", "MMCA.Common.UI.Web", "wwwroot", "offline.html");
            }
        }

        throw new InvalidOperationException("MMCA.Common.slnx not found above the test output directory.");
    }

    [GeneratedRegex("<section lang=\"es\">.*?</section>", RegexOptions.Singleline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SpanishBlock { get; }

    [GeneratedRegex(@"\son[a-z]+\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex InlineEventHandler { get; }
}
