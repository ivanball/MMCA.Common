using AwesomeAssertions;
using MMCA.Common.Shared.Globalization;

namespace MMCA.Common.Shared.Tests.Globalization;

/// <summary>
/// Runs the cases that call <see cref="SupportedCultures.Configure"/> alone: the configured list is
/// process-wide static state that every other culture test in this assembly reads.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SupportedCulturesStateCollection
{
    /// <summary>The collection name the list-mutating tests share.</summary>
    public const string Name = "SupportedCultures configured list";
}

/// <summary>
/// The host-configured culture list (C7, ADR-027): <see cref="SupportedCultures.Configure"/> widens
/// <see cref="SupportedCultures.All"/> past <see cref="SupportedCultures.FrameworkCultures"/>,
/// <see cref="SupportedCultures.Validate"/> rejects a malformed list, and null or empty restores the
/// framework list. Every case restores the framework list on dispose.
/// </summary>
[Collection(SupportedCulturesStateCollection.Name)]
public sealed class SupportedCulturesConfigureTests : IDisposable
{
    public void Dispose() => SupportedCultures.Configure(null);

    [Fact]
    public void FrameworkCultures_AreTheDefaultAndSpanish() =>
        SupportedCultures.FrameworkCultures.Should().Equal(SupportedCultures.Default, "es");

    [Fact]
    public void Configure_Null_RestoresTheFrameworkCultures()
    {
        SupportedCultures.Configure(["en-US", "es", "fr"]);

        SupportedCultures.Configure(null);

        SupportedCultures.All.Should().Equal(SupportedCultures.FrameworkCultures);
    }

    [Fact]
    public void Configure_Empty_RestoresTheFrameworkCultures()
    {
        SupportedCultures.Configure(["en-US", "fr"]);

        SupportedCultures.Configure([]);

        SupportedCultures.All.Should().Equal(SupportedCultures.FrameworkCultures);
    }

    [Fact]
    public void Configure_OnlyBlankEntries_RestoresTheFrameworkCultures()
    {
        SupportedCultures.Configure(["en-US", "fr"]);

        SupportedCultures.Configure([string.Empty, "  ", null]);

        SupportedCultures.All.Should().Equal(SupportedCultures.FrameworkCultures);
    }

    [Fact]
    public void Configure_WithFrench_MakesFrenchSupported()
    {
        SupportedCultures.Configure(["en-US", "es", "fr"]);

        SupportedCultures.IsSupported("fr").Should().BeTrue();
        SupportedCultures.IsSupported("FR").Should().BeTrue();
        SupportedCultures.IsSupported("de").Should().BeFalse();
    }

    [Fact]
    public void Configure_WithFrench_ResolvesARegionalFrenchToFrench()
    {
        SupportedCultures.Configure(["en-US", "es", "fr"]);

        SupportedCultures.ResolveClosest("fr-CA").Should().Be("fr");
        SupportedCultures.ResolveClosest("es-MX").Should().Be("es");
        SupportedCultures.ResolveClosest("de-DE").Should().Be(SupportedCultures.Default);
    }

    [Fact]
    public void Configure_KeepsTheDefaultFirst_AndTheRestInConfiguredOrder()
    {
        SupportedCultures.Configure(["fr", " es ", "en-US", "pt-BR"]);

        SupportedCultures.All.Should().Equal("en-US", "fr", "es", "pt-BR");
    }

    [Fact]
    public void Configure_ADefaultInAnotherCase_IsNotListedTwice()
    {
        SupportedCultures.Configure(["fr", "EN-us"]);

        SupportedCultures.All.Should().Equal("en-US", "fr");
    }

    [Fact]
    public void Configure_WithoutFrench_FrenchIsNotSupported()
    {
        SupportedCultures.Configure(["en-US", "es"]);

        SupportedCultures.IsSupported("fr").Should().BeFalse();
        SupportedCultures.ResolveClosest("fr-CA").Should().Be(SupportedCultures.Default);
    }

    [Theory]
    [InlineData("english")]
    [InlineData("e")]
    [InlineData("en_US")]
    [InlineData("en-")]
    [InlineData("12")]
    public void Validate_RejectsAMalformedName(string culture)
    {
        var problems = SupportedCultures.Validate(["en-US", culture]);

        problems.Should().ContainSingle().Which.Should().Contain(culture);
    }

    [Fact]
    public void Validate_RejectsThePseudoLocale()
    {
        var problems = SupportedCultures.Validate(["en-US", SupportedCultures.PseudoLocale]);

        problems.Should().ContainSingle().Which.Should().Contain(SupportedCultures.PseudoLocale);
    }

    [Fact]
    public void Validate_RejectsADuplicate_CaseInsensitively()
    {
        var problems = SupportedCultures.Validate(["en-US", "fr", "FR"]);

        problems.Should().ContainSingle().Which.Should().Contain("more than once");
    }

    [Fact]
    public void Validate_RejectsAListWithoutTheDefault()
    {
        var problems = SupportedCultures.Validate(["es", "fr"]);

        problems.Should().ContainSingle().Which.Should().Contain(SupportedCultures.Default);
    }

    [Fact]
    public void Validate_NamesEveryProblem()
    {
        var problems = SupportedCultures.Validate(["fr", "fr", "bad_name", SupportedCultures.PseudoLocale]);

        problems.Should().HaveCount(4, "a malformed name, the pseudo locale, a duplicate and the missing default are each reported");
    }

    [Fact]
    public void Validate_AcceptsAValidList() =>
        SupportedCultures.Validate(["en-US", "es", "fr", "pt-BR", "zh-Hant-TW"]).Should().BeEmpty();

    [Fact]
    public void Configure_Throws_OnAnInvalidList_AndKeepsThePreviousList()
    {
        SupportedCultures.Configure(["en-US", "fr"]);

        var act = () => SupportedCultures.Configure(["fr", "de"]);

        act.Should().Throw<ArgumentException>().Which.Message.Should().Contain(SupportedCultures.ConfigurationKey);
        SupportedCultures.All.Should().Equal("en-US", "fr");
    }

    [Fact]
    public void Configure_Throws_OnThePseudoLocale()
    {
        var act = () => SupportedCultures.Configure(["en-US", SupportedCultures.PseudoLocale]);

        act.Should().Throw<ArgumentException>();
        SupportedCultures.All.Should().Equal(SupportedCultures.FrameworkCultures);
    }
}
