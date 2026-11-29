using System.Globalization;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Services;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Common.Conformance;

/// <summary>
/// A first visit to a list (<c>/probes</c>, no URL state, nothing in memory) whose sessionStorage DOES
/// hold state, in the narrow order that lost it: the first-render hydrate writes the recovered entry
/// into <see cref="ListPageStateService"/>, the grid's first load then completes and saves its own state
/// over that entry, and only after that does the page look at what the hydrate recovered. The recovered
/// state must still win, or the user's restored page and filters are silently dropped.
/// </summary>
public sealed class ProbeListPageRecoveredStateRaceTests : BunitTestBase
{
    private const string NavInteropModulePath = "./_content/MMCA.Common.UI/nav-interop.js";
    private const string FreshLink = "/probes";

    private readonly Mock<IProbeRowClient> _client = new();
    private readonly TaskCompletionSource<Result<(IReadOnlyList<ProbeRow> Items, int TotalItems)>> _firstFetch = new();
    private int _fetches;

    public ProbeListPageRecoveredStateRaceTests()
    {
        Services.AddSingleton(_client.Object);
        _client
            .Setup(c => c.GetPagedAsync(
                It.IsAny<Dictionary<string, (string Operator, string Value)>>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns((Dictionary<string, (string Operator, string Value)> _, int pageNumber, int pageSize, string? _, string? _, CancellationToken _) =>
                Interlocked.Increment(ref _fetches) == 1 ? _firstFetch.Task : Task.FromResult(Page(pageNumber, pageSize)));

        ConfigureDataGridListPageHost();
    }

    [Fact]
    public async Task FirstVisit_WhenTheFirstLoadSavesAfterTheHydrateWrote_TheRecoveredStateStillWins()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo(FreshLink);
        var hydrate = JSInterop.SetupModule(NavInteropModulePath).Setup<ListPageState?>("sessionGet", _ => true);
        var states = Services.GetRequiredService<ListPageStateService>();
        RenderMudProviders();
        var cut = RenderUnderTest<ProbeListPageDeepLinkRestoreTests.RestoreObservingProbeListPage>(_ => { });

        // Both round trips are outstanding: the grid's first fetch and the sessionStorage read.
        await cut.WaitForAssertionAsync(() =>
        {
            Volatile.Read(ref _fetches).Should().Be(1);
            hydrate.Invocations.Should().NotBeEmpty();
        });

        await cut.InvokeAsync(() =>
        {
            // The hydrate answers off the renderer thread, so the service writes the recovered entry at
            // once while the page's own continuation queues behind this callback...
            var recovered = new ListPageState { Page = 1, PageSize = 5 };
            var answer = new Thread(() => hydrate.SetResult(recovered));
            answer.Start();
            answer.Join();
            SpinWait.SpinUntil(() => ReferenceEquals(states.GetState(FreshLink), recovered), TimeSpan.FromSeconds(10))
                .Should().BeTrue("the hydrate writes the recovered entry before the page sees it");

            // ...and the grid's first load completes in between, saving its own state over that entry.
            _firstFetch.SetResult(Page(1, 10));
        });

        await cut.Instance.RestoreApplied.WaitAsync(TimeSpan.FromSeconds(30), Xunit.TestContext.Current.CancellationToken);

        await cut.WaitForAssertionAsync(
            () => _client.Verify(
                c => c.GetPagedAsync(
                    It.IsAny<Dictionary<string, (string Operator, string Value)>>(),
                    2,
                    5,
                    It.IsAny<string?>(),
                    It.IsAny<string?>(),
                    It.IsAny<CancellationToken>()),
                Times.AtLeastOnce(),
                "the state recovered from sessionStorage reloads the grid onto its page and page size"),
            TimeSpan.FromSeconds(5));
        await cut.WaitForAssertionAsync(() =>
        {
            var saved = states.GetState(FreshLink);
            saved.Should().NotBeNull();
            saved!.Page.Should().Be(1);
            saved.PageSize.Should().Be(5);
        });
    }

    private static string RowName(int n) => string.Create(CultureInfo.InvariantCulture, $"Row {n:D2}");

    private static Result<(IReadOnlyList<ProbeRow> Items, int TotalItems)> Page(int pageNumber, int pageSize)
    {
        const int total = 36;
        var first = (pageNumber - 1) * pageSize + 1;
        var count = Math.Max(0, Math.Min(pageSize, total - first + 1));
        IReadOnlyList<ProbeRow> rows = [.. Enumerable.Range(first, count).Select(n => new ProbeRow(n, RowName(n)))];
        return Result.Success<(IReadOnlyList<ProbeRow> Items, int TotalItems)>((rows, total));
    }
}
