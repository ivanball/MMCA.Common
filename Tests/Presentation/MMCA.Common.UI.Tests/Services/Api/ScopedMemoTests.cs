using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Services.Api;

namespace MMCA.Common.UI.Tests.Services.Api;

/// <summary>
/// <see cref="ScopedMemo{T}"/>, the per-scope single-flight memo lifted from the ADC
/// <c>EventLookupService</c> and <c>SpeakerLookupService</c> copies. Pins the four properties those
/// copies relied on: one in-flight fetch is shared, only a success is kept for the time-to-live, the
/// caller's token cancels only its own await, and a fetch superseded by <c>Invalidate</c> never stamps
/// the entry that replaced it.
/// </summary>
public sealed class ScopedMemoTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

    private int _fetchCount;

    [Fact]
    public async Task GetAsync_SharesOneInFlightFetch_BetweenConcurrentCallers()
    {
        var gate = new TaskCompletionSource<Result<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var memo = Memo(() => gate.Task);

        var first = memo.GetAsync(TestContext.Current.CancellationToken);
        var second = memo.GetAsync(TestContext.Current.CancellationToken);
        gate.SetResult(Result.Success("events"));

        (await first).Value.Should().Be("events");
        (await second).Value.Should().Be("events");
        _fetchCount.Should().Be(1, "overlapping callers in one scope share the fetch");
    }

    [Fact]
    public async Task GetAsync_ReusesASuccess_WithinTheTimeToLive()
    {
        var memo = Memo(() => Task.FromResult(Result.Success("events")));

        await memo.GetAsync(TestContext.Current.CancellationToken);
        _clock.Advance(Ttl - TimeSpan.FromSeconds(1));
        await memo.GetAsync(TestContext.Current.CancellationToken);

        _fetchCount.Should().Be(1);
    }

    [Fact]
    public async Task GetAsync_ReadsAgain_OnceTheTimeToLiveHasPassed()
    {
        var memo = Memo(() => Task.FromResult(Result.Success("events")));

        await memo.GetAsync(TestContext.Current.CancellationToken);
        _clock.Advance(Ttl);
        await memo.GetAsync(TestContext.Current.CancellationToken);

        _fetchCount.Should().Be(2);
    }

    [Fact]
    public async Task GetAsync_DoesNotKeepAFailedResult()
    {
        var memo = Memo(() => Task.FromResult(Result.Failure<string>(Error.Unexpected("Lookup.Failed", "down"))));

        (await memo.GetAsync(TestContext.Current.CancellationToken)).IsFailure.Should().BeTrue();
        await memo.GetAsync(TestContext.Current.CancellationToken);

        _fetchCount.Should().Be(2, "a transient outage heals on the next read instead of being remembered");
    }

    [Fact]
    public async Task GetAsync_DoesNotKeepAFaultedFetch()
    {
        var memo = Memo(() => Task.FromException<Result<string>>(new HttpRequestException("reset")));

        Func<Task> act = () => memo.GetAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<HttpRequestException>();
        await act.Should().ThrowAsync<HttpRequestException>();
        _fetchCount.Should().Be(2);
    }

    [Fact]
    public async Task Invalidate_DropsTheMemoizedValue()
    {
        var memo = Memo(() => Task.FromResult(Result.Success("events")));

        await memo.GetAsync(TestContext.Current.CancellationToken);
        memo.Invalidate();
        await memo.GetAsync(TestContext.Current.CancellationToken);

        _fetchCount.Should().Be(2);
    }

    [Fact]
    public async Task AFetchSupersededByInvalidate_DoesNotStampTheReplacement()
    {
        var gates = new Queue<TaskCompletionSource<Result<string>>>();
        var memo = Memo(() =>
        {
            var gate = new TaskCompletionSource<Result<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            gates.Enqueue(gate);
            return gate.Task;
        });

        var stale = memo.GetAsync(TestContext.Current.CancellationToken);
        var staleGate = gates.Dequeue();
        memo.Invalidate();
        var fresh = memo.GetAsync(TestContext.Current.CancellationToken);
        var freshGate = gates.Dequeue();

        // The replacement fails, then the superseded fetch succeeds: had it stamped the TTL, the
        // failed replacement would be served for five minutes.
        freshGate.SetResult(Result.Failure<string>(Error.Unexpected("Lookup.Failed", "down")));
        await fresh;
        staleGate.SetResult(Result.Success("stale"));
        await stale;

        _ = memo.GetAsync(TestContext.Current.CancellationToken);

        _fetchCount.Should().Be(3);
    }

    [Fact]
    public async Task ACallerCancellation_AbandonsOnlyThatCallersAwait()
    {
        var gate = new TaskCompletionSource<Result<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var memo = Memo(() => gate.Task);
        using var disposed = new CancellationTokenSource();

        var abandoned = memo.GetAsync(disposed.Token);
        var other = memo.GetAsync(TestContext.Current.CancellationToken);
        await disposed.CancelAsync();
        gate.SetResult(Result.Success("events"));

        Func<Task> act = () => abandoned;
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await other).Value.Should().Be("events", "the shared fetch must survive one page disposing");
        _fetchCount.Should().Be(1);
    }

    [Fact]
    public void Constructor_RefusesANonPositiveTimeToLive()
    {
        Action act = () => _ = new ScopedMemo<string>(() => Task.FromResult(Result.Success("x")), TimeSpan.Zero, _clock);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Constructor_RefusesANullFetch()
    {
        Action act = () => _ = new ScopedMemo<string>(null!, Ttl, _clock);

        act.Should().Throw<ArgumentNullException>();
    }

    private ScopedMemo<string> Memo(Func<Task<Result<string>>> fetch) =>
        new(
            () =>
            {
                _fetchCount++;
                return fetch();
            },
            Ttl,
            _clock);
}
