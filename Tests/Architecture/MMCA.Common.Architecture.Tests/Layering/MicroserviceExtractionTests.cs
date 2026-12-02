using MMCA.Common.Architecture.Tests.Governance;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Layering;

/// <summary>
/// Transport-boundary rule (Domain/Application/Shared stay free of broker clients, Grpc and Protobuf), driven by
/// the shared <see cref="MicroserviceExtractionTestsBase"/>. Common-framework-specific abstraction placement
/// lives in <see cref="FrameworkSanityTests"/>; the Grpc package's own layer rules live in
/// <see cref="LayerDependencyTestsBase"/>.
/// </summary>
public sealed class MicroserviceExtractionTests : MicroserviceExtractionTestsBase
{
    protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();
}
