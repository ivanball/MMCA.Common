using MMCA.Common.Architecture.Tests.ErrorCodeFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Contracts;

/// <summary>
/// Self-test for the error-catalog rules shipped in <c>MMCA.Common.Testing.Architecture</c>
/// (<see cref="ErrorCatalogTestsBase"/>). The rules read codes out of IL, so this points a map at THIS
/// assembly, whose <c>ErrorCodeFixtures</c> compile the catalog they must judge, and pins each
/// behaviour: a cross-type collision fails, one code reused across two branches of a single type does
/// not, an unprefixed code fails, an allowlisted shared code is exempt, and a code built at run time
/// is reported as UNVERIFIABLE rather than passed or failed, and the scan reads the module Domain,
/// Application, Shared, API and Infrastructure layers but not a module UI layer or a framework layer.
/// </summary>
public sealed class ErrorCatalogFitnessTests
{
    private static readonly string[] SharedCodes = ["Error.NotFound"];

    private readonly FixtureModuleMap _map = new();

    [Fact]
    public void DuplicateCode_AcrossTwoTypes_IsFlagged()
    {
        var act = () => ArchitectureRules.ErrorCodesAreUnique(_map, SharedCodes);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("Tickets.NotFound", "the same code is constructed by two different types");
        message.Should().Contain(nameof(TicketErrors));
        message.Should().Contain(nameof(DuplicateTicketErrors));
    }

    [Fact]
    public void CodeReusedAcrossBranchesOfOneType_IsNotADuplicate()
    {
        var act = () => ArchitectureRules.ErrorCodesAreUnique(_map, SharedCodes);

        act.Should().Throw<XunitException>()
            .Which.Message.Should().NotContain(
                "Tickets.Invalid",
                "one error with two exits in the same type is not a catalog collision");
    }

    [Fact]
    public void SharedCode_OnTheAllowList_IsExemptFromUniqueness()
    {
        var withoutTheList = () => ArchitectureRules.ErrorCodesAreUnique(_map, []);
        var withTheList = () => ArchitectureRules.ErrorCodesAreUnique(_map, SharedCodes);

        withoutTheList.Should().Throw<XunitException>()
            .Which.Message.Should().Contain(
                "\"Error.NotFound\"",
                "two types construct the code, so it is a collision until the allow list names it");
        withTheList.Should().Throw<XunitException>()
            .Which.Message.Should().NotContain(
                "\"Error.NotFound\"",
                "the generic statics on Error exist to be reused, which is what the allow list records");
    }

    [Fact]
    public void UnprefixedCode_IsFlagged()
    {
        var act = () => ArchitectureRules.ErrorCodesUseAnAllowedPrefix(_map, IsTicketsCode, SharedCodes);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("SomethingBroke", "a code with no module prefix must be reported");
        message.Should().Contain(nameof(UnprefixedErrors), "the report must name the owning type");
    }

    // L199: Error.TooManyRequests is a code-first factory like its siblings, so its code is read
    // into the catalog rather than escaping both gates unreported.
    [Fact]
    public void TooManyRequestsCode_IsReadIntoTheCatalog()
    {
        var act = () => ArchitectureRules.ErrorCodesUseAnAllowedPrefix(_map, IsTicketsCode, SharedCodes);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("TooFast", "a code built through Error.TooManyRequests is part of the catalog");
        message.Should().Contain(nameof(ThrottledErrors), "the report must name the owning type");
    }

    [Theory]
    [InlineData("RefusedUnauthorized")]
    [InlineData("RefusedForbidden")]
    [InlineData("RefusedUnprocessable")]
    [InlineData("RefusedUnavailable")]
    [InlineData("RefusedUnexpected")]
    public void CodeOfEveryRefusalFactory_IsReadIntoTheCatalog(string code)
    {
        var act = () => ArchitectureRules.ErrorCodesUseAnAllowedPrefix(_map, IsTicketsCode, SharedCodes);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain($"\"{code}\"", "every code-first factory on Error feeds the catalog");
        message.Should().Contain(nameof(RefusalErrors), "the report must name the owning type");
    }

    [Fact]
    public void PrefixedCodes_AndAllowedSharedCodes_PassThePrefixRule()
    {
        var act = () => ArchitectureRules.ErrorCodesUseAnAllowedPrefix(_map, IsTicketsCode, SharedCodes);

        var message = act.Should().Throw<XunitException>(
            "the unprefixed fixture keeps the rule failing").Which.Message;

        message.Should().NotContain("Tickets.AlreadyClosed", "a correctly prefixed code must pass");
        message.Should().NotContain("Error.NotFound", "an allowlisted shared code is exempt from the prefix rule");
    }

    [Fact]
    public void DynamicCode_IsReportedAsUnverifiable()
    {
        var act = () => ArchitectureRules.ErrorCodesUseAnAllowedPrefix(_map, IsTicketsCode, SharedCodes);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("UNVERIFIABLE", "a code the scan cannot read is neither passed nor failed");
        message.Should().Contain(nameof(DynamicErrors), "the blind spot must name the method that owns it");
    }

    [Fact]
    public void DistinctCodeCount_CountsTheLiteralCatalog()
    {
        var count = ArchitectureRules.DistinctErrorCodeCount(_map);

        count.Should().BeGreaterThanOrEqualTo(
            5,
            "the fixtures compile Tickets.NotFound, Tickets.AlreadyClosed, Tickets.Invalid, SomethingBroke and Error.NotFound as literals");
    }

    [Fact]
    public void CodeHandedToCommonInvariants_CollidingWithAnotherType_IsFlagged()
    {
        var act = () => ArchitectureRules.ErrorCodesAreUnique(_map, SharedCodes);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("Tickets.Subject.Empty", "a code passed to CommonInvariants is part of the catalog");
        message.Should().Contain(nameof(TicketInvariants), "the type calling the helper owns the code");
        message.Should().Contain(nameof(SubjectErrors));
    }

    [Fact]
    public void UnprefixedCodeHandedToAGenericInvariantHelper_IsFlagged()
    {
        var act = () => ArchitectureRules.ErrorCodesUseAnAllowedPrefix(_map, IsTicketsCode, SharedCodes);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("TicketIdMissing", "a generic Ensure* helper takes its code in the same trailing position");
        message.Should().NotContain("Tickets.Subject.TooLong", "a correctly prefixed invariant code passes");
    }

    [Fact]
    public void CodeHandedToTheCallerGuard_IsRead()
    {
        var act = () => ArchitectureRules.ErrorCodesUseAnAllowedPrefix(_map, IsTicketsCode, SharedCodes);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("CallerMissing", "a code passed to RequireUserId is part of the catalog");
        message.Should().Contain(nameof(CallerGuardErrors), "the type calling the guard owns the code");
    }

    [Fact]
    public void CallerGuardCode_SharedAcrossTypes_IsNotADuplicate()
    {
        var act = () => ArchitectureRules.ErrorCodesAreUnique(_map, SharedCodes);

        act.Should().Throw<XunitException>()
            .Which.Message.Should().NotContain(
                "\"CallerMissing\"",
                "a RequireUserId code is the module's one no-caller refusal, shared by design");
    }

    [Fact]
    public void CodeFollowedByAnInterpolatedMessage_IsRead()
    {
        var act = () => ArchitectureRules.ErrorCodesUseAnAllowedPrefix(_map, IsTicketsCode, SharedCodes);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("SubjectOverLimit", "the string handler an interpolated message builds is stepped over, not a blind spot");
        message.Should().NotContain(
            $"? {nameof(TicketInvariants)}.{nameof(TicketInvariants.EnsureSubjectWithin)}",
            "a code the walk can read is not reported as UNVERIFIABLE");
    }

    [Fact]
    public void DistinctCodeCount_IncludesInvariantHelperCodes()
    {
        var count = ArchitectureRules.DistinctErrorCodeCount(_map);

        count.Should().BeGreaterThanOrEqualTo(
            9,
            "the five literal factory codes plus Tickets.Subject.Empty, Tickets.Subject.TooLong, TicketIdMissing and SubjectOverLimit");
    }

    [Theory]
    [InlineData(Layer.Domain)]
    [InlineData(Layer.Application)]
    [InlineData(Layer.Shared)]
    [InlineData(Layer.Api)]
    [InlineData(Layer.Infrastructure)]
    public void ModuleLayersThatHandCodesToClients_AreRead(Layer layer) =>
        ArchitectureRules.DistinctErrorCodeCount(new SingleLayerMap(layer, isModule: true)).Should().BeGreaterThanOrEqualTo(
            9,
            $"a module {layer} assembly hands its codes to a client, so the catalog reads it");

    [Fact]
    public void ModuleUiLayer_IsNotRead() =>
        ArchitectureRules.DistinctErrorCodeCount(new SingleLayerMap(Layer.Ui, isModule: true)).Should().Be(
            0,
            "a UI layer consumes codes rather than owning them");

    [Theory]
    [InlineData(Layer.Application)]
    [InlineData(Layer.Shared)]
    [InlineData(Layer.Api)]
    [InlineData(Layer.Infrastructure)]
    public void FrameworkLayers_AreNotRead(Layer layer) =>
        ArchitectureRules.DistinctErrorCodeCount(new SingleLayerMap(layer, isModule: false)).Should().Be(
            0,
            "framework layers are not the consumer's catalog");

    /// <summary>The fixture catalog's prefix convention, standing in for a consumer's module names.</summary>
    private static bool IsTicketsCode(string code) => code.StartsWith("Tickets.", StringComparison.Ordinal);

    /// <summary>
    /// A map registering this test assembly as a MODULE Application layer: the catalog rules read the
    /// per-module Domain, Application, Shared, API and Infrastructure assemblies, deliberately
    /// skipping UI and framework layers.
    /// </summary>
    private sealed class FixtureModuleMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            Module("Tickets", Layer.Application, typeof(TicketErrors).Assembly),
        ];
    }

    /// <summary>This test assembly registered once, as one module or framework layer.</summary>
    private sealed class SingleLayerMap(Layer layer, bool isModule) : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            isModule
                ? Module("Tickets", layer, typeof(TicketErrors).Assembly)
                : Framework(layer, typeof(TicketErrors).Assembly),
        ];
    }
}
