using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Contracts.Grpc;

/// <summary>
/// Self-tests for the published gRPC contract check (C14): reading the <c>.proto</c> files at a git ref
/// through <see cref="ArchitectureRules.BuildPublishedProtoContract"/>, and the breaking-change rule
/// that compares the published lines with the working tree. The git cases read this repo's own
/// committed fixture proto at <c>HEAD</c>, whose merge base with <c>HEAD</c> is itself.
/// </summary>
public sealed class PublishedProtoContractTests
{
    private const string SolutionFileName = "MMCA.Common.slnx";

    private const string CatalogProto = "Tests/Architecture/MMCA.Common.Architecture.Tests/TestData/fitness-catalog.proto";

    /// <summary>The committed contract lines of <c>fitness-catalog.proto</c>.</summary>
    private static readonly string[] FrozenContract =
    [
        "enum mmca.fitness.ProductReply.Availability.AVAILABILITY_IN_STOCK = 1",
        "enum mmca.fitness.ProductReply.Availability.AVAILABILITY_UNSPECIFIED = 0",
        "message mmca.fitness.GetProductRequest.culture = 2 : optional string",
        "message mmca.fitness.GetProductRequest.product_id = 1 : int32",
        "message mmca.fitness.ProductReply.Dimensions.height = 2 : double",
        "message mmca.fitness.ProductReply.Dimensions.width = 1 : double",
        "message mmca.fitness.ProductReply.availability = 4 : Availability",
        "message mmca.fitness.ProductReply.name = 2 : string",
        "message mmca.fitness.ProductReply.product_id = 1 : int32",
        "message mmca.fitness.ProductReply.tags = 3 : repeated string",
        "service mmca.fitness.CatalogService.GetProduct(GetProductRequest) returns (ProductReply)",
        "service mmca.fitness.CatalogService.StreamProducts(GetProductRequest) returns (stream ProductReply)",
    ];

    private static string RepoRoot => ArchitectureMapBase.FindRepoRoot(SolutionFileName);

    [Fact]
    public void BuildPublished_AtHead_ReturnsTheCommittedContractLines()
    {
        var published = ArchitectureRules.BuildPublishedProtoContract(RepoRoot, [CatalogProto], "HEAD");

        published.IsAvailable.Should().BeTrue(published.UnavailableReason);
        published.UnavailableReason.Should().BeNull();
        published.Ref.Should().Be("HEAD");
        published.Commit.Should().NotBeNullOrWhiteSpace("the merge base the contract was read at is recorded");
        published.Contract.Should().Equal(FrozenContract);
    }

    [Fact]
    public void BuildPublished_AcceptsABackslashPath()
    {
        var published = ArchitectureRules.BuildPublishedProtoContract(
            RepoRoot, [CatalogProto.Replace('/', '\\')], "HEAD");

        published.IsAvailable.Should().BeTrue(published.UnavailableReason);
        published.Contract.Should().Equal(FrozenContract, "git reads tree paths with forward slashes whatever the caller passed");
    }

    [Fact]
    public void BuildPublished_WithAnUnresolvableRef_IsUnavailableWithAReason()
    {
        const string missingRef = "refs/heads/mmca-no-such-branch-for-the-published-contract-test";

        var published = ArchitectureRules.BuildPublishedProtoContract(RepoRoot, [CatalogProto], missingRef);

        published.IsAvailable.Should().BeFalse();
        published.UnavailableReason.Should().NotBeNullOrWhiteSpace().And.Contain(missingRef);
        published.Ref.Should().Be(missingRef);
        published.Commit.Should().BeNull();
        published.Contract.Should().BeEmpty();
    }

    [Fact]
    public void BuildPublished_APathAbsentAtTheBase_ContributesNothing()
    {
        var published = ArchitectureRules.BuildPublishedProtoContract(
            RepoRoot,
            [CatalogProto, "Tests/Architecture/MMCA.Common.Architecture.Tests/TestData/not-at-the-base.proto"],
            "HEAD");

        published.IsAvailable.Should().BeTrue("a file new since the base is an addition, not a read failure");
        published.Contract.Should().Equal(FrozenContract);
    }

    [Fact]
    public void BuildPublished_OnlyPathsAbsentAtTheBase_IsAvailableAndEmpty()
    {
        var published = ArchitectureRules.BuildPublishedProtoContract(
            RepoRoot,
            ["Tests/Architecture/MMCA.Common.Architecture.Tests/TestData/not-at-the-base.proto"],
            "HEAD");

        published.IsAvailable.Should().BeTrue();
        published.Contract.Should().BeEmpty();
    }

    [Fact]
    public void FindBreaking_ReportsARemovedLine()
    {
        var current = FrozenContract.Where(l => !l.Contains("StreamProducts", StringComparison.Ordinal)).ToList();

        var breaking = ArchitectureRules.FindBreakingProtoChanges(FrozenContract, current);

        breaking.Should().Equal(
            "service mmca.fitness.CatalogService.StreamProducts(GetProductRequest) returns (stream ProductReply)");
    }

    [Fact]
    public void FindBreaking_ReportsARenumberedFieldByItsPublishedLine()
    {
        var current = FrozenContract
            .Select(l => l == "message mmca.fitness.GetProductRequest.product_id = 1 : int32"
                ? "message mmca.fitness.GetProductRequest.product_id = 7 : int32"
                : l)
            .ToList();

        var breaking = ArchitectureRules.FindBreakingProtoChanges(FrozenContract, current);

        breaking.Should().Equal("message mmca.fitness.GetProductRequest.product_id = 1 : int32");
    }

    [Fact]
    public void FindBreaking_IgnoresAnAddition()
    {
        string[] current =
        [
            .. FrozenContract,
            "service mmca.fitness.CatalogService.DeleteProduct(GetProductRequest) returns (ProductReply)",
            "message mmca.fitness.GetProductRequest.region = 3 : string",
        ];

        ArchitectureRules.FindBreakingProtoChanges(FrozenContract, current).Should().BeEmpty();
    }

    [Fact]
    public void FindBreaking_SortsTheRemovedLinesOrdinally()
    {
        var breaking = ArchitectureRules.FindBreakingProtoChanges(FrozenContract, []);

        breaking.Should().Equal(FrozenContract.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AssertNoBreaking_PassesWithNoRemoval()
    {
        var act = () => ArchitectureRules.AssertNoBreakingProtoChanges(
            FrozenContract, [.. FrozenContract, "message mmca.fitness.GetProductRequest.region = 3 : string"], NoneAccepted());

        act.Should().NotThrow();
    }

    [Fact]
    public void AssertNoBreaking_FailsOnAnUnacceptedRemoval()
    {
        const string removed = "message mmca.fitness.ProductReply.tags = 3 : repeated string";

        var act = () => ArchitectureRules.AssertNoBreakingProtoChanges(
            FrozenContract, FrozenContract.Where(l => l != removed).ToList(), NoneAccepted());

        act.Should().Throw<Exception>().Which.Message.Should().Contain(removed);
    }

    [Fact]
    public void AssertNoBreaking_PassesWhenTheRemovalIsAcceptedWithAReason()
    {
        const string removed = "message mmca.fitness.ProductReply.tags = 3 : repeated string";
        var accepted = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [removed] = "every peer reading tags ships in the same deploy",
        };

        var act = () => ArchitectureRules.AssertNoBreakingProtoChanges(
            FrozenContract, FrozenContract.Where(l => l != removed).ToList(), accepted);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AssertNoBreaking_FailsWhenTheAcceptedRemovalHasABlankReason(string reason)
    {
        const string removed = "message mmca.fitness.ProductReply.tags = 3 : repeated string";
        var accepted = new Dictionary<string, string>(StringComparer.Ordinal) { [removed] = reason };

        var act = () => ArchitectureRules.AssertNoBreakingProtoChanges(
            FrozenContract, FrozenContract.Where(l => l != removed).ToList(), accepted);

        act.Should().Throw<Exception>().Which.Message.Should().Contain(removed, "a removal accepted without a reason is not a decision anyone recorded");
    }

    private static Dictionary<string, string> NoneAccepted() => new(StringComparer.Ordinal);
}
