using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Testing.Support;
using Moq;
using Xunit;

namespace MMCA.Common.Testing.Tests.Support;

/// <summary>
/// Covers <see cref="ConflictRetryStandIn"/> as a handler test meets it: which scope each attempt runs in,
/// which failed saves run again, and what comes out when none of the attempts goes through.
/// </summary>
public sealed class ConflictRetryStandInTests
{
    private static readonly Provider Caller = new("caller");
    private static readonly Provider First = new("first");
    private static readonly Provider Second = new("second");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithACallerScope_TheFirstAttemptRunsThere_ThenTheFreshScopesInOrder_TheLastOneRepeating()
    {
        var ranIn = await ScopesOfAsync(new ConflictRetryOptions { CallerScope = Caller, MaxAttempts = 5 }, conflicts: 4);

        ranIn.Should().Equal(Caller, First, Second, Second, Second);
    }

    [Fact]
    public async Task WithoutACallerScope_TheFirstAttemptHasTheFirstFreshScope()
    {
        var ranIn = await ScopesOfAsync(new ConflictRetryOptions(), conflicts: 1);

        ranIn.Should().Equal(First, Second);
    }

    [Fact]
    public async Task OnRetry_IsToldTheNumberOfEachLostAttempt_AndItsConflict()
    {
        Exception[] conflicts = [ConflictRetryStandIn.RowVersionConflict(), ConflictRetryStandIn.RowVersionConflict()];
        var told = new List<(int Attempt, Exception Conflict)>();
        var attempts = 0;

        var answer = await ConflictRetryStandIn.Over(First).RunAsync(
            (_, _) => attempts++ < conflicts.Length ? Task.FromException<string>(conflicts[attempts - 1]) : Task.FromResult("saved"),
            new ConflictRetryOptions { OnRetry = (attempt, conflict) => told.Add((attempt, conflict)) },
            Ct);

        answer.Should().Be("saved");
        told.Select(static retry => retry.Attempt).Should().Equal(1, 2);
        told.Select(static retry => retry.Conflict).Should().Equal(conflicts);
    }

    [Fact]
    public async Task AMovedRowVersion_RunsAgain_WithoutBeingAskedFor()
    {
        var attempts = 0;

        var answer = await ConflictRetryStandIn.Over(First).RunAsync(
            (_, _) => ++attempts == 1 ? Task.FromException<int>(ConflictRetryStandIn.RowVersionConflict()) : Task.FromResult(attempts),
            cancellationToken: Ct);

        answer.Should().Be(2);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task AUniqueViolation_RunsAgain_OnlyWhenTheHandlerAsksForIt(bool asked, int expectedAttempts)
    {
        var violation = ConflictRetryStandIn.UniqueViolation();
        var attempts = 0;

        var run = () => ConflictRetryStandIn.Over(First).RunAsync(
            (_, _) => ++attempts == 1 ? Task.FromException<int>(violation) : Task.FromResult(attempts),
            new ConflictRetryOptions { RetryUniqueViolations = asked },
            Ct);

        if (asked)
        {
            (await run()).Should().Be(expectedAttempts);
        }
        else
        {
            (await run.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(violation);
        }

        attempts.Should().Be(expectedAttempts);
    }

    [Fact]
    public async Task WhenEveryAttemptLoses_TheLastConflictItselfComesOut()
    {
        var thrown = new List<Exception>();

        var run = () => ConflictRetryStandIn.Over(First).RunAsync(
            (_, _) =>
            {
                thrown.Add(ConflictRetryStandIn.RowVersionConflict());
                return Task.FromException<int>(thrown[^1]);
            },
            new ConflictRetryOptions { MaxAttempts = 2 },
            Ct);

        var conflict = (await run.Should().ThrowAsync<Exception>()).Which;
        thrown.Should().HaveCount(2);
        conflict.Should().BeSameAs(thrown[1]);
    }

    [Fact]
    public async Task ACallerThatGaveUp_GetsNoFurtherAttempt()
    {
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var tokens = new List<CancellationToken>();

        var run = () => ConflictRetryStandIn.Over(First).RunAsync<int>(
            async (_, token) =>
            {
                tokens.Add(token);
                await giveUp.CancelAsync();
                throw ConflictRetryStandIn.RowVersionConflict();
            },
            cancellationToken: giveUp.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        tokens.Should().Equal([giveUp.Token], "the attempt gets the caller's token, and no second one starts");
    }

    [Fact]
    public async Task AnyOtherException_ComesOutAtOnce()
    {
        var failure = new InvalidOperationException("The order is closed.");
        var attempts = 0;

        var run = () => ConflictRetryStandIn.Over(First).RunAsync(
            (_, _) =>
            {
                attempts++;
                return Task.FromException<int>(failure);
            },
            new ConflictRetryOptions { RetryUniqueViolations = true },
            Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        attempts.Should().Be(1);
    }

    [Fact]
    public void ANullOrEmptyListOfScopes_IsRefused()
    {
        var none = () => ConflictRetryStandIn.Over();
        var missing = () => ConflictRetryStandIn.Over(null!);

        none.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("freshScopes.Length");
        missing.Should().Throw<ArgumentNullException>().WithParameterName("freshScopes");
    }

    [Fact]
    public async Task ADetectorTheTestHandsIn_DecidesWhatIsAConflict()
    {
        var own = new TimeoutException("Another engine's way to say the row moved.");
        var detector = Mock.Of<IConcurrencyConflictDetector>(d => d.IsConcurrencyConflict(own));
        await using var services = new ServiceCollection().BuildServiceProvider();
        var attempts = 0;

        var answer = await new ConflictRetryStandIn(services.GetRequiredService<IServiceScopeFactory>(), detector).RunAsync(
            (_, _) => ++attempts == 1 ? Task.FromException<int>(own) : Task.FromResult(attempts),
            cancellationToken: Ct);

        answer.Should().Be(2);
    }

    // The scopes the attempts ran in, over a retry with two fresh ones; the first attempts lose.
    private static async Task<List<IServiceProvider>> ScopesOfAsync(ConflictRetryOptions options, int conflicts)
    {
        var ranIn = new List<IServiceProvider>();
        await ConflictRetryStandIn.Over(First, Second).RunAsync(
            (services, _) =>
            {
                ranIn.Add(services);
                return ranIn.Count <= conflicts
                    ? Task.FromException<int>(ConflictRetryStandIn.RowVersionConflict())
                    : Task.FromResult(0);
            },
            options,
            Ct);
        return ranIn;
    }

    private sealed class Provider(string name) : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;

        public override string ToString() => name;
    }
}
