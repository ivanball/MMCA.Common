using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Contracts.Grpc;

/// <summary>
/// Runs the cases that set process environment variables alone: <c>GITHUB_BASE_REF</c> is set for real
/// inside a pull-request job, and any rule reading it mid-run would see the test's value.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ContractRefEnvironmentCollection
{
    /// <summary>The collection name the environment-mutating tests share.</summary>
    public const string Name = "Published contract ref environment";
}

/// <summary>
/// Precedence of <see cref="ArchitectureRules.ResolvePublishedContractRef"/>: the override variable,
/// then <c>origin/&lt;GITHUB_BASE_REF&gt;</c>, then the default. Each case saves both variables and
/// restores them on dispose, so a CI pull-request job keeps its real values.
/// </summary>
[Collection(ContractRefEnvironmentCollection.Name)]
public sealed class PublishedContractRefTests : IDisposable
{
    private const string BaseRefVariable = "GITHUB_BASE_REF";

    private readonly string? _originalOverride = Environment.GetEnvironmentVariable(ArchitectureRules.PublishedContractRefVariable);
    private readonly string? _originalBaseRef = Environment.GetEnvironmentVariable(BaseRefVariable);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ArchitectureRules.PublishedContractRefVariable, _originalOverride);
        Environment.SetEnvironmentVariable(BaseRefVariable, _originalBaseRef);
    }

    [Fact]
    public void OverrideVariable_WinsOverTheBaseRefAndTheDefault()
    {
        Set(overrideRef: "  origin/release-1  ", baseRef: "main");

        ArchitectureRules.ResolvePublishedContractRef("origin/main").Should().Be("origin/release-1", "the override is trimmed and wins");
    }

    [Fact]
    public void BaseRef_IsReadAsTheOriginBranch_WhenNoOverride()
    {
        Set(overrideRef: null, baseRef: " develop ");

        ArchitectureRules.ResolvePublishedContractRef("origin/main").Should().Be("origin/develop");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", "   ")]
    public void Default_IsUsed_WhenNeitherVariableIsSet(string? overrideRef, string? baseRef)
    {
        Set(overrideRef, baseRef);

        ArchitectureRules.ResolvePublishedContractRef("origin/main").Should().Be("origin/main");
    }

    [Fact]
    public void BlankOverride_FallsThroughToTheBaseRef()
    {
        Set(overrideRef: "   ", baseRef: "main");

        ArchitectureRules.ResolvePublishedContractRef("origin/trunk").Should().Be("origin/main");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankDefault_Throws(string defaultRef)
    {
        var act = () => ArchitectureRules.ResolvePublishedContractRef(defaultRef);

        act.Should().Throw<ArgumentException>();
    }

    private static void Set(string? overrideRef, string? baseRef)
    {
        Environment.SetEnvironmentVariable(ArchitectureRules.PublishedContractRefVariable, overrideRef);
        Environment.SetEnvironmentVariable(BaseRefVariable, baseRef);
    }
}
