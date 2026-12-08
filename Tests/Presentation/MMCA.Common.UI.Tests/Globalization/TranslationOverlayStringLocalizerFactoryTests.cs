using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using MMCA.Common.UI.Globalization;

namespace MMCA.Common.UI.Tests.Globalization;

/// <summary>
/// The host translation overlay for framework UI resources (C7, ADR-027): with a translation registered
/// through <c>AddUiResourceTranslations</c>, a culture the framework does not ship reads the host's
/// string, the framework's own cultures read the framework's, and a key the host left out falls back to
/// the framework. Uses in-memory localizers, not resx, so the cases pin the overlay rule alone.
/// </summary>
public sealed class TranslationOverlayStringLocalizerFactoryTests
{
    private static readonly Dictionary<string, string> FrameworkStrings = new(StringComparer.Ordinal)
    {
        ["Greeting"] = "Hello",
        ["Farewell"] = "Goodbye",
        ["Count"] = "{0} items",
    };

    private static readonly Dictionary<string, string> FrenchStrings = new(StringComparer.Ordinal)
    {
        ["Greeting"] = "Bonjour",
        ["Count"] = "{0} articles",
    };

    [Fact]
    public void AddUiResourceTranslations_RegistersTheTranslation()
    {
        var services = new ServiceCollection();

        services.AddUiResourceTranslations<FrameworkAnchor, FrenchAnchor>();

        services.BuildServiceProvider().GetServices<UiResourceTranslation>()
            .Should().ContainSingle().Which.Should().Be(new UiResourceTranslation(typeof(FrameworkAnchor), typeof(FrenchAnchor)));
    }

    [Theory]
    [InlineData("fr")]
    [InlineData("fr-CA")]
    public void AnAddedCulture_ReadsTheHostsTranslation(string culture)
    {
        var localizer = Localizer();

        WithUiCulture(culture, () =>
        {
            localizer["Greeting"].Value.Should().Be("Bonjour");
            localizer["Greeting"].ResourceNotFound.Should().BeFalse();
            localizer["Count", 3].Value.Should().Be("3 articles");
        });
    }

    [Fact]
    public void AnAddedCulture_FallsBackToTheFramework_ForAKeyTheHostLeftOut()
    {
        var localizer = Localizer();

        WithUiCulture("fr", () => localizer["Farewell"].Value.Should().Be("Goodbye"));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("es")]
    [InlineData("es-MX")]
    [InlineData("qps-Ploc")]
    public void AFrameworkCultureOrThePseudoLocale_ReadsTheFrameworkString(string culture)
    {
        var localizer = Localizer();

        WithUiCulture(culture, () =>
        {
            localizer["Greeting"].Value.Should().Be("Hello", "the host's translations never override the framework's own cultures");
            localizer["Count", 3].Value.Should().Be("3 items");
        });
    }

    [Fact]
    public void GetAllStrings_UnderAnAddedCulture_MergesTheTranslationOverTheFramework()
    {
        var localizer = Localizer();

        WithUiCulture("fr", () =>
            localizer.GetAllStrings(includeParentCultures: true)
                .ToDictionary(s => s.Name, s => s.Value, StringComparer.Ordinal)
                .Should().BeEquivalentTo(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Greeting"] = "Bonjour",
                    ["Farewell"] = "Goodbye",
                    ["Count"] = "{0} articles",
                }));
    }

    [Fact]
    public void GetAllStrings_UnderAFrameworkCulture_IsTheFrameworksOwn()
    {
        var localizer = Localizer();

        WithUiCulture("es", () =>
            localizer.GetAllStrings(includeParentCultures: true)
                .ToDictionary(s => s.Name, s => s.Value, StringComparer.Ordinal)
                .Should().BeEquivalentTo(FrameworkStrings));
    }

    [Fact]
    public void TheFirstRegisteredTranslation_Wins()
    {
        var services = new ServiceCollection()
            .AddUiResourceTranslations<FrameworkAnchor, FrenchAnchor>()
            .AddUiResourceTranslations<FrameworkAnchor, SecondFrenchAnchor>();
        var factory = Factory(services);
        var localizer = factory.Create(typeof(FrameworkAnchor));

        WithUiCulture("fr", () =>
        {
            localizer["Greeting"].Value.Should().Be("Bonjour", "the first translation has the key");
            localizer["Farewell"].Value.Should().Be("Au revoir", "the second translation fills a key the first lacks");
        });
    }

    [Fact]
    public void AResourceWithNoTranslation_GetsTheInnerLocalizerUnchanged()
    {
        var inner = new FakeInnerFactory();
        var factory = new TranslationOverlayStringLocalizerFactory(
            inner, [new UiResourceTranslation(typeof(FrameworkAnchor), typeof(FrenchAnchor))]);

        var localizer = factory.Create(typeof(UntranslatedAnchor));

        localizer.Should().BeOfType<DictionaryLocalizer>("no overlay wraps a resource the host did not translate");
        WithUiCulture("fr", () => localizer["Greeting"].Value.Should().Be("Hi"));
    }

    [Fact]
    public void CreateByName_PassesThroughToTheInnerFactory()
    {
        var factory = new TranslationOverlayStringLocalizerFactory(new FakeInnerFactory(), []);

        factory.Create("Some.Resource", "Some.Assembly")["Greeting"].Value.Should().Be("by-name");
    }

    private static StringLocalizer<FrameworkAnchor> Localizer()
    {
        var services = new ServiceCollection().AddUiResourceTranslations<FrameworkAnchor, FrenchAnchor>();
        return new StringLocalizer<FrameworkAnchor>(Factory(services));
    }

    private static TranslationOverlayStringLocalizerFactory Factory(IServiceCollection services) =>
        new(new FakeInnerFactory(), services.BuildServiceProvider().GetServices<UiResourceTranslation>());

    private static void WithUiCulture(string culture, Action assert)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            assert();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    private sealed class FrameworkAnchor;

    private sealed class FrenchAnchor;

    private sealed class SecondFrenchAnchor;

    private sealed class UntranslatedAnchor;

    /// <summary>Stands in for the resx-backed factory: one fixed string table per resource type.</summary>
    private sealed class FakeInnerFactory : IStringLocalizerFactory
    {
        public IStringLocalizer Create(Type resourceSource) => resourceSource switch
        {
            _ when resourceSource == typeof(FrameworkAnchor) => new DictionaryLocalizer(FrameworkStrings),
            _ when resourceSource == typeof(FrenchAnchor) => new DictionaryLocalizer(FrenchStrings),
            _ when resourceSource == typeof(SecondFrenchAnchor) => new DictionaryLocalizer(new(StringComparer.Ordinal)
            {
                ["Greeting"] = "Salut",
                ["Farewell"] = "Au revoir",
            }),
            _ => new DictionaryLocalizer(new(StringComparer.Ordinal) { ["Greeting"] = "Hi" }),
        };

        public IStringLocalizer Create(string baseName, string location) =>
            new DictionaryLocalizer(new(StringComparer.Ordinal) { ["Greeting"] = "by-name" });
    }

    /// <summary>An in-memory localizer that reports a missing key the way the resx one does.</summary>
    private sealed class DictionaryLocalizer(Dictionary<string, string> strings) : IStringLocalizer
    {
        public LocalizedString this[string name] =>
            strings.TryGetValue(name, out var value)
                ? new LocalizedString(name, value, resourceNotFound: false)
                : new LocalizedString(name, name, resourceNotFound: true);

        public LocalizedString this[string name, params object[] arguments]
        {
            get
            {
                var format = this[name];
                return new LocalizedString(
                    name,
                    string.Format(CultureInfo.InvariantCulture, format.Value, arguments),
                    format.ResourceNotFound);
            }
        }

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) =>
            strings.Select(static s => new LocalizedString(s.Key, s.Value, resourceNotFound: false));
    }
}
