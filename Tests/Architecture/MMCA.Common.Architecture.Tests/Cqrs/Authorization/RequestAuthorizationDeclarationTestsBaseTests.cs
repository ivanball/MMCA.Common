using MMCA.Common.Architecture.Tests.RequestAuthorizationFixtures;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Cqrs.Authorization;

/// <summary>
/// Adversarial coverage for <see cref="RequestAuthorizationDeclarationTestsBase"/> and its rule: each
/// assertion must FAIL on the drift it claims to catch. The scan is narrowed to the fixtures named here.
/// The drifted subclasses are private so xUnit does not collect their inherited facts.
/// </summary>
public sealed class RequestAuthorizationDeclarationTestsBaseTests
{
    private static readonly Type[] Compliant =
        [typeof(GatedFixtureCommand), typeof(OpenFixtureQuery), typeof(InheritsOpenFixtureCommand)];

    [Fact]
    public void Base_Fails_NamingEachKindOfDrift()
    {
        var assert = new DriftedTests().Requests_DeclareTheirAuthorization;

        var message = assert.Should().Throw<Exception>().Which.Message;
        message.Should().Contain(nameof(UndeclaredFixtureCommand) + " declares neither", "a request with no declaration runs for any caller");
        message.Should().Contain(nameof(BothFixtureQuery) + " declares both", "the open mark is a lie when the permission is enforced");
        message.Should().Contain(nameof(BlankReasonFixtureCommand) + " carries [AuthorizationNotRequired] with no reason", "an empty reason is no review");
        message.Should().NotContain(nameof(GatedFixtureCommand)).And.NotContain(nameof(OpenFixtureQuery))
            .And.NotContain(nameof(InheritsOpenFixtureCommand), "the open declaration is inherited");
    }

    [Fact]
    public void Base_Accepts_AReviewedUndeclaredRequest_ButNeverAContradiction()
    {
        var reviewed = new ReviewedTests();

        FluentActions.Invoking(reviewed.Requests_DeclareTheirAuthorization).Should().NotThrow();
        FluentActions.Invoking(reviewed.ReviewedUndeclaredRequests_HaveNoStaleEntries).Should().NotThrow();
        FluentActions.Invoking(reviewed.ScannedRequests_MeetTheFloor).Should().NotThrow();

        FluentActions.Invoking(new ReviewedContradictionTests().Requests_DeclareTheirAuthorization)
            .Should().Throw<Exception>("a review exempts only a request with no declaration, never one declaring both")
            .Which.Message.Should().Contain(nameof(BothFixtureQuery));
    }

    [Fact]
    public void Base_Fails_WhenAReviewedEntryNamesADeclaredOrMissingRequest()
    {
        var assert = new StaleTests().ReviewedUndeclaredRequests_HaveNoStaleEntries;

        var message = assert.Should().Throw<Exception>().Which.Message;
        message.Should().Contain(nameof(GatedFixtureCommand), "a request that now declares a permission no longer needs the review");
        message.Should().Contain("NoLongerThere", "a renamed or removed request leaves its entry behind");
    }

    [Fact]
    public void Base_FindsAnUnmarkedRequestThroughItsHandler()
    {
        var scan = new UnmarkedTests();

        scan.ScannedRequestNames.Should().Contain(typeof(UnmarkedFixtureCommand).FullName!,
            "a request without the optional result-type marker still runs through its handler");
        FluentActions.Invoking(scan.Requests_DeclareTheirAuthorization)
            .Should().Throw<Exception>().Which.Message.Should().Contain(nameof(UnmarkedFixtureCommand) + " declares neither");
    }

    // Common ships GetUserPreferencesQuery with an abstract handler base only, so its own run missed it.
    [Fact]
    public void Scan_FindsARequestThatOnlyAnAbstractHandlerBaseNames() =>
        ArchitectureRules.CqrsRequestTypes([typeof(BaseHandledFixtureQuery).Assembly]).Should().Contain(typeof(BaseHandledFixtureQuery));

    [Fact]
    public void Base_Fails_WhenNothingWasScanned() =>
        FluentActions.Invoking(new EmptyScanTests().ScannedRequests_MeetTheFloor).Should().Throw<Exception>();

    [Fact]
    public void Rule_FailsOnAnUndeclaredRequest_AndHonorsTheReviewedList()
    {
        var assemblies = new[] { typeof(UndeclaredFixtureCommand).Assembly };

        // The test assembly also holds the contradicting fixtures, so the assertion checks naming only.
        FluentActions.Invoking(() => ArchitectureRules.RequestsDeclareAuthorization(assemblies))
            .Should().Throw<Exception>().Which.Message.Should().Contain(typeof(UndeclaredFixtureCommand).FullName!);
        FluentActions.Invoking(() => ArchitectureRules.RequestsDeclareAuthorization(assemblies, [typeof(UndeclaredFixtureCommand).FullName!]))
            .Should().Throw<Exception>().Which.Message.Should().NotContain(typeof(UndeclaredFixtureCommand).FullName!);
    }

    private abstract class FixtureScopedTests(params Type[] scanned) : RequestAuthorizationDeclarationTestsBase
    {
        protected override IReadOnlyCollection<Assembly> TargetAssemblies { get; } = [typeof(GatedFixtureCommand).Assembly];

        protected override bool IncludeRequest(Type request) => scanned.Contains(request);
    }

    private sealed class DriftedTests() : FixtureScopedTests(
        [.. Compliant, typeof(UndeclaredFixtureCommand), typeof(BothFixtureQuery), typeof(BlankReasonFixtureCommand)]);

    private sealed class ReviewedTests() : FixtureScopedTests([.. Compliant, typeof(UndeclaredFixtureCommand)])
    {
        protected override IReadOnlyCollection<string> ReviewedUndeclaredRequests { get; } = [typeof(UndeclaredFixtureCommand).FullName!];

        protected override int MinimumScannedRequests => 4;
    }

    private sealed class ReviewedContradictionTests() : FixtureScopedTests([.. Compliant, typeof(BothFixtureQuery)])
    {
        protected override IReadOnlyCollection<string> ReviewedUndeclaredRequests { get; } = [typeof(BothFixtureQuery).FullName!];
    }

    private sealed class StaleTests() : FixtureScopedTests(Compliant)
    {
        protected override IReadOnlyCollection<string> ReviewedUndeclaredRequests { get; } =
            [typeof(GatedFixtureCommand).FullName!, "Fixture.NoLongerThere"];
    }

    private sealed class UnmarkedTests() : FixtureScopedTests([.. Compliant, typeof(UnmarkedFixtureCommand)])
    {
        public IReadOnlyList<string> ScannedRequestNames => [.. Requests().Select(request => request.FullName!)];
    }

    private sealed class EmptyScanTests() : FixtureScopedTests([])
    {
        protected override int MinimumScannedRequests => 1;
    }
}
