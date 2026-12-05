using MMCA.Common.Architecture.Tests.CancellationFixtures;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Cqrs;

/// <summary>
/// Verifies the <c>AsyncMethodsDeclareTrailingCancellationToken</c> fitness function against
/// deliberately-shaped fixture services: it flags a missing, misplaced or misnamed token, leaves a
/// compliant service (and a non-async or non-public member) alone, honors the per-method exemption list,
/// and never flags a signature the repo does not own.
/// </summary>
public sealed class CancellationTokenFitnessTests
{
    [Fact]
    public void Rule_FlagsMissingToken_ButNotCompliantOrNonAsyncMembers()
    {
        var message = RunRule();

        message.Should().Contain($"{nameof(MissingTokenFixtureService)}.RunAsync", "the method takes no token");
        message.Should().Contain(
            $"{nameof(MissingTokenFixtureService)}.PingAsync",
            "a parameterless async method is not excused: the token would simply be its only parameter");
        message.Should().NotContain(nameof(CompliantFixtureService), "every one of its async methods trails the token");
        message.Should().NotContain("HiddenAsync", "non-public methods are out of scope");
    }

    [Fact]
    public void Rule_FlagsMisplacedAndMisnamedTokens()
    {
        var message = RunRule();

        message.Should().Contain($"{nameof(MisplacedTokenFixtureService)}.RunAsync");
        message.Should().Contain("must be the LAST parameter");
        message.Should().Contain($"{nameof(MisnamedTokenFixtureService)}.RunAsync");
        message.Should().Contain("must be named 'cancellationToken'");
    }

    [Fact]
    public void Rule_HonorsExemptions_AndSignaturesTheRepoDoesNotOwn()
    {
        RunRule().Should().Contain(
            $"{nameof(ExemptableFixtureService)}.LegacyAsync",
            "without an exemption the offender is reported");

        var exempted = RunRule([$"{nameof(ExemptableFixtureService)}.LegacyAsync"]);

        exempted.Should().NotContain($"{nameof(ExemptableFixtureService)}.LegacyAsync");
        RunRule([$"{typeof(ExemptableFixtureService).FullName}.LegacyAsync"]).Should().NotContain(
            $"{nameof(ExemptableFixtureService)}.LegacyAsync",
            "a full-type-name entry exempts that one type");
        exempted.Should().NotContain(
            "MoveNextAsync",
            "an implicit implementation of an interface declared outside the map is auto-exempt: the signature is externally fixed");
    }

    // TI-204: the framework exemption names MMCA.Common's hub by its full type name. The real hub is
    // exempt under the base (CancellationTokenConventionTests runs it over CommonArchitectureMap); a
    // fixture that only shares its simple name is checked like any other type.
    [Fact]
    public void Base_ExemptsOnlyTheFrameworkHub_NotATypeSharingItsSimpleName()
    {
        RunRule().Should().Contain(
            $"{nameof(NotificationHub)}.JoinChannelAsync",
            "the bare rule reports the token-less hub-shaped methods");

        var act = new BaseProbe().AsyncMethods_ShouldDeclare_TrailingCancellationToken;

        var message = act.Should().Throw<Exception>("the other fixtures still offend").Which.Message;
        message.Should().Contain(
            $"{typeof(NotificationHub).FullName}.JoinChannelAsync",
            "the framework exemption is keyed on the framework hub's full name, not on the simple name");
        message.Should().Contain($"{typeof(NotificationHub).FullName}.LeaveChannelAsync");
        message.Should().NotContain($"{nameof(ExemptableFixtureService)}.LegacyAsync", "the subclass list still applies alongside them");
        message.Should().Contain($"{nameof(MissingTokenFixtureService)}.RunAsync");
    }

    private static string RunRule(IReadOnlyCollection<string>? exemptMethods = null)
    {
        var act = () => ArchitectureRules.AsyncMethodsDeclareTrailingCancellationToken(
            new CancellationTestMap(),
            exemptMethods);

        return act.Should().Throw<Exception>().Which.Message;
    }

    /// <summary>A base subclass with no override of the framework list, private so xUnit does not collect its fact.</summary>
    private sealed class BaseProbe : CancellationTokenConventionTestsBase
    {
        protected override IArchitectureMap Map { get; } = new CancellationTestMap();

        protected override IReadOnlyList<string> CancellationTokenExemptMethods =>
            [$"{nameof(ExemptableFixtureService)}.LegacyAsync"];
    }

    /// <summary>A map whose single Application layer is this test assembly, so the fixtures are in scope.</summary>
    private sealed class CancellationTestMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
            [Framework(Layer.Application, typeof(CancellationTokenFitnessTests).Assembly)];
    }
}
