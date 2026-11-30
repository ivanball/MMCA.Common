using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Contracts;

/// <summary>
/// The framework's own run of the shared base over <see cref="CommonArchitectureMap"/>: no Common
/// assembly puts a FluentValidation default code on the wire (ToErrors, the one sanctioned reader of
/// the raw code, synthesizes a real code from it).
/// </summary>
public sealed class ValidationErrorCodeTests : ValidationErrorCodeTestsBase
{
    protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();
}
