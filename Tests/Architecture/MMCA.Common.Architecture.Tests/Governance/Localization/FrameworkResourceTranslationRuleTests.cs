using MMCA.Common.API.Resources;
using MMCA.Common.Architecture.Tests.Governance.Localization.TranslationFixtures;
using MMCA.Common.Testing.Architecture;
using MMCA.Common.UI.Resources;

namespace MMCA.Common.Architecture.Tests.Governance.Localization;

/// <summary>
/// Self-tests for <see cref="ArchitectureRules.FrameworkResourcesAreTranslated"/> (C7), the rule behind
/// <see cref="AddedCultureTranslationTestsBase"/>: a culture is translated only by a non-blank value for
/// exactly that culture, never by the neutral English or a parent culture.
/// </summary>
public sealed class FrameworkResourceTranslationRuleTests
{
    private static Dictionary<Type, IReadOnlyCollection<Type>> SelfTranslated(params Type[] anchors) =>
        anchors.ToDictionary(static a => a, static a => (IReadOnlyCollection<Type>)[a]);

    [Fact]
    public void Passes_WhenTheTranslatingAnchorHasEveryKeyForTheCulture()
    {
        var map = SelfTranslated(typeof(ErrorResources), typeof(SharedResource));

        var act = () => ArchitectureRules.FrameworkResourcesAreTranslated(["es"], map);

        act.Should().NotThrow();
    }

    [Fact]
    public void Passes_WhenNoCultureIsAdded()
    {
        var map = SelfTranslated(typeof(ErrorResources));

        var act = () => ArchitectureRules.FrameworkResourcesAreTranslated([], map);

        act.Should().NotThrow();
    }

    [Fact]
    public void Fails_NamingCultureAnchorAndKey_WhenTheCultureHasNoTranslation()
    {
        var map = SelfTranslated(typeof(PartialFixture));

        var act = () => ArchitectureRules.FrameworkResourcesAreTranslated(["fr"], map);

        act.Should().Throw<Exception>()
            .Where(static e => e.Message.Contains("fr: PartialFixture.Greeting", StringComparison.Ordinal)
                && e.Message.Contains("fr: PartialFixture.Farewell", StringComparison.Ordinal));
    }

    [Fact]
    public void Fails_ForABlankValue_ButNotForTheKeyTheCultureTranslates()
    {
        var map = SelfTranslated(typeof(PartialFixture));

        var act = () => ArchitectureRules.FrameworkResourcesAreTranslated(["es"], map);

        act.Should().Throw<Exception>()
            .Where(static e => e.Message.Contains("es: PartialFixture.Farewell", StringComparison.Ordinal)
                && !e.Message.Contains("PartialFixture.Greeting", StringComparison.Ordinal));
    }

    [Fact]
    public void DoesNotConsultTheParentCulture_ForARegionalCulture()
    {
        var map = SelfTranslated(typeof(ErrorResources));

        var act = () => ArchitectureRules.FrameworkResourcesAreTranslated(["es-MX"], map);

        act.Should().Throw<Exception>()
            .Where(static e => e.Message.Contains("es-MX: ErrorResources.", StringComparison.Ordinal));
    }

    [Fact]
    public void ThrowsOnNullArguments()
    {
        var map = SelfTranslated(typeof(ErrorResources));

        var nullCultures = () => ArchitectureRules.FrameworkResourcesAreTranslated(null!, map);
        var nullMap = () => ArchitectureRules.FrameworkResourcesAreTranslated(["es"], null!);

        nullCultures.Should().Throw<ArgumentNullException>();
        nullMap.Should().Throw<ArgumentNullException>();
    }
}
