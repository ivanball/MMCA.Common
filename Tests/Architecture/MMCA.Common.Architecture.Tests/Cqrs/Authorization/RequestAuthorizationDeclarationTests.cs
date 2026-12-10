using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Cqrs.Authorization;

/// <summary>
/// Common adopts its own request authorization rule (STRIDE-E-001): every concrete command and query the
/// framework packages ship implements <c>IRequiresPermission</c> or says why it is open.
/// </summary>
public sealed class RequestAuthorizationDeclarationTests : RequestAuthorizationDeclarationTestsBase
{
    protected override IReadOnlyCollection<Assembly> TargetAssemblies { get; } =
        [.. new CommonArchitectureMap().Layers.Select(layer => layer.Assembly).Distinct()];

    protected override int MinimumScannedRequests => 1;
}
