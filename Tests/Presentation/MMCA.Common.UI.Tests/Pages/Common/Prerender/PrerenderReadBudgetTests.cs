using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Pages.Common;
using MMCA.Common.UI.Services.Api;

namespace MMCA.Common.UI.Tests.Pages.Common.Prerender;

/// <summary>
/// The server pre-render gives one read five seconds and then answers a timeout; the interactive render
/// waits as long as the client does; and a page that goes away is a cancellation, not a timeout.
/// </summary>
public sealed class PrerenderReadBudgetTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly TaskCompletionSource<Result<int>> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Bounded_AReadThatNeverAnswers_TimesOutAfterTheBudget()
    {
        // The read ignores its token, like one that shares an in-flight fetch.
        var run = PrerenderReadBudget.RunAsync(bounded: true, _time, _ => _pending.Task, Xunit.TestContext.Current.CancellationToken);
        _time.Advance(PrerenderReadBudget.Budget - TimeSpan.FromMilliseconds(1));
        run.IsCompleted.Should().BeFalse();

        _time.Advance(TimeSpan.FromMilliseconds(1));

        var result = await run;
        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(HttpResultExecutor.TimeoutErrorCode);
    }

    [Fact]
    public async Task Bounded_AReadThatAnswersInTime_IsReturnedAsItIs()
    {
        var run = PrerenderReadBudget.RunAsync(bounded: true, _time, _ => _pending.Task, Xunit.TestContext.Current.CancellationToken);

        _pending.SetResult(Result.Success(7));

        (await run).Value.Should().Be(7);
    }

    [Fact]
    public async Task Unbounded_TheReadGetsThePagesOwnToken_AndNoBudget()
    {
        using var page = new CancellationTokenSource();
        CancellationToken seen = default;

        var run = PrerenderReadBudget.RunAsync(
            bounded: false,
            _time,
            token =>
            {
                seen = token;
                return _pending.Task;
            },
            page.Token);
        _time.Advance(TimeSpan.FromMinutes(1));

        run.IsCompleted.Should().BeFalse();
        seen.Should().Be(page.Token);
        _pending.SetResult(Result.Success(1));
        (await run).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Bounded_APageThatGoesAway_IsACancellation_NotATimeout()
    {
        using var page = new CancellationTokenSource();
        var run = PrerenderReadBudget.RunAsync(bounded: true, _time, _ => _pending.Task, page.Token);

        await page.CancelAsync();

        var wait = async () => await run;
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }
}
