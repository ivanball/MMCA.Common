using MMCA.Common.Architecture.Tests.ScopedLoadFixtures;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Security;

/// <summary>
/// Self-tests of <see cref="ScopedEntityLoadTestsBase"/> over the scoped-load fixtures. The subclasses
/// are private so xUnit does not collect their inherited facts as tests of their own.
/// </summary>
public sealed class ScopedEntityLoadTestsBaseTests
{
    private static readonly string[] Violations =
    [
        Entry<DeletesInBulkUnscoped>(),
        Entry<LoadsByIdUnscoped>(),
        typeof(ReadsRawQueryUnscoped).FullName + ":ProviderScopedFixtureEntity",
    ];

    [Fact]
    public void Base_Reports_ExactlyTheLoadsThatSkipTheScope() =>
        new DriftedTests().UnscopedLoadsForTest().Should().Equal(
            Violations,
            "a load in an async body, a raw query in a static helper and a set-based write all reach another caller's rows; a scoped load, an add and an entity without a provider do not");

    [Fact]
    public void Base_Fails_NamingTheTypeAndTheEntity()
    {
        var assert = new DriftedTests().ScopedEntities_AreLoadedThroughTheirScope;

        assert.Should().Throw<Exception>().Which.Message.Should().Contain(Entry<LoadsByIdUnscoped>());
    }

    [Fact]
    public void Base_Accepts_ReviewedLoads()
    {
        var reviewed = new ReviewedTests(Violations.ToDictionary(v => v, _ => "no caller", StringComparer.Ordinal));

        var assert = () =>
        {
            reviewed.ScopedEntities_AreLoadedThroughTheirScope();
            reviewed.ReviewedUnscopedLoads_AreCurrentAndExplained();
            reviewed.ScopedEntities_MeetTheFloor();
        };

        assert.Should().NotThrow();
    }

    [Fact]
    public void Base_Fails_WhenAReviewedEntryIsStaleOrHasNoReason()
    {
        var assert = new ReviewedTests(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Entry<LoadsInsideTheScope>()] = "now scoped",
            [Entry<LoadsByIdUnscoped>()] = " ",
        }).ReviewedUnscopedLoads_AreCurrentAndExplained;

        var message = assert.Should().Throw<Exception>().Which.Message;
        message.Should().Contain(nameof(LoadsInsideTheScope), "an entry that no longer matches hides a later change");
        message.Should().Contain(nameof(LoadsByIdUnscoped), "an entry without a reason was not reviewed");
    }

    [Fact]
    public void Base_Fails_WhenNoEntityIsScoped()
    {
        var assert = new NothingScopedTests().ScopedEntities_MeetTheFloor;

        assert.Should().Throw<Exception>();
    }

    private static string Entry<T>() => typeof(T).FullName + ":ProviderScopedFixtureEntity";

    private class DriftedTests : ScopedEntityLoadTestsBase
    {
        protected override IReadOnlyCollection<Assembly> TargetAssemblies => [typeof(LoadsByIdUnscoped).Assembly];

        internal IReadOnlyCollection<string> UnscopedLoadsForTest() => [.. UnscopedLoads()];
    }

    private sealed class ReviewedTests(IReadOnlyDictionary<string, string> reviewed) : DriftedTests
    {
        protected override IReadOnlyDictionary<string, string> ReviewedUnscopedLoads => reviewed;
    }

    private sealed class NothingScopedTests : ScopedEntityLoadTestsBase
    {
        // The Shared package declares no scope provider.
        protected override IReadOnlyCollection<Assembly> TargetAssemblies => [typeof(Shared.Abstractions.Result).Assembly];
    }
}
