using AwesomeAssertions;
using MMCA.Common.Domain.Invariants;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Globalization;

namespace MMCA.Common.Domain.Tests.Invariants;

/// <summary>
/// Runs the cases that call <see cref="SupportedCultures.Configure"/> alone: the configured list is
/// process-wide static state the other preferred-culture invariant tests read.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SupportedCulturesStateCollection
{
    /// <summary>The collection name the list-mutating tests share.</summary>
    public const string Name = "SupportedCultures configured list";
}

/// <summary>
/// The preferred-culture invariant reads the host-configured list (C7, ADR-027), so a culture the host
/// adds is a valid preference and one it does not add is still refused. The framework list is restored
/// on dispose.
/// </summary>
[Collection(SupportedCulturesStateCollection.Name)]
public sealed class PreferredCultureConfiguredTests : IDisposable
{
    public void Dispose() => SupportedCultures.Configure(null);

    [Fact]
    public void EnsurePreferredCultureIsValid_AcceptsAConfiguredThirdCulture()
    {
        SupportedCultures.Configure(["en-US", "es", "fr"]);

        Result result = CommonInvariants.EnsurePreferredCultureIsValid("fr", "Code", "Message", "Source", "Target");

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void EnsurePreferredCultureIsValid_RefusesACultureTheHostDidNotAdd()
    {
        SupportedCultures.Configure(["en-US", "es", "fr"]);

        Result result = CommonInvariants.EnsurePreferredCultureIsValid("de", "Test.Culture.Invalid", "Message", "Source", "Target");

        result.IsFailure.Should().BeTrue();
        result.Errors[0].Code.Should().Be("Test.Culture.Invalid");
    }

    [Fact]
    public void EnsurePreferredCultureIsValid_RefusesFrench_WithTheFrameworkList()
    {
        SupportedCultures.Configure(null);

        Result result = CommonInvariants.EnsurePreferredCultureIsValid("fr", "Code", "Message", "Source", "Target");

        result.IsFailure.Should().BeTrue();
    }
}
