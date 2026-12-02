using MMCA.Common.Architecture.Tests.ConcurrencyFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Domain;

/// <summary>
/// Optimistic-concurrency convention (no <c>*UpdateRequest</c> carries a token in its body), driven
/// by the shared <see cref="ConcurrencyConventionTestsBase"/>. MMCA.Common is module-less and the
/// rule scans only module Shared, Application and API assemblies, while
/// <see cref="CommonArchitectureMap"/> declares framework layers alone, so the inherited run is vacuous
/// here. The fixture facts below are what keep the rule honest: they register this assembly, whose
/// <c>ConcurrencyFixtures</c> compile a body-token update request, under each scanned module layer and
/// assert the rule bites, and under a framework layer and assert it does not.
/// </summary>
public sealed class ConcurrencyConventionTests : ConcurrencyConventionTestsBase
{
    protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

    [Theory]
    [InlineData(Layer.Shared)]
    [InlineData(Layer.Application)]
    [InlineData(Layer.Api)]
    public void BodyTokenUpdateRequest_InAScannedModuleLayer_IsFlagged(Layer layer)
    {
        var act = () => ArchitectureRules.UpdateRequestsAreNotConcurrencyAware(new FixtureMap(module: "Tickets", layer));

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain(nameof(TicketUpdateRequest));
        message.Should().Contain(nameof(RoomsControllerFixture.RoomUpdateRequest), "a request record nested in a controller is judged too");
        message.Should().NotContain(nameof(TicketNoteUpdateRequest), "an update request with no body token passes");
        message.Should().NotContain(nameof(TicketDetail), "a read DTO may expose the token");
    }

    [Fact]
    public void BodyTokenUpdateRequest_InAFrameworkLayer_IsNotScanned()
    {
        var act = () => ArchitectureRules.UpdateRequestsAreNotConcurrencyAware(new FixtureMap(module: string.Empty, Layer.Shared));

        act.Should().NotThrow("framework layers are not a module's write surface");
    }

    private sealed class FixtureMap(string module, Layer layer) : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            new LayerRef(module, layer, typeof(TicketUpdateRequest).Assembly, $"MMCA.Common.{module}.{layer}"),
        ];
    }
}
