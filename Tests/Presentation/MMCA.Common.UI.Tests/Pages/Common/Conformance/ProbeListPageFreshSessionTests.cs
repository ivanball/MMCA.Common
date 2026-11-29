using System.Globalization;
using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Services;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Common.Conformance;

/// <summary>
/// A first visit to a list (<c>/probes</c>, no URL state, nothing in memory) rendered through the real
/// <c>DataGridListPageBase</c> and <c>ListPageShell</c>, with the first-render sessionStorage hydrate held
/// so the grid's first load completes before it answers (a slow device, or a circuit whose interop round
/// trips outlast the API call). The first load saves its own state in memory before the hydrate is read;
/// that save must not be taken for state the hydrate recovered, or the grid loads twice and a page that
/// toasts on a failed lookup during its load toasts twice (Store OrderList).
/// </summary>
public sealed class ProbeListPageFreshSessionTests : BunitTestBase
{
    private const string NavInteropModulePath = "./_content/MMCA.Common.UI/nav-interop.js";
    private const string FreshLink = "/probes";

    private readonly Mock<IProbeRowClient> _client = new();

    public ProbeListPageFreshSessionTests()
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
            .ReturnsAsync((Dictionary<string, (string Operator, string Value)> _, int pageNumber, int pageSize, string? _, string? _, CancellationToken _) =>
                Page(pageNumber, pageSize));

        ConfigureDataGridListPageHost();
    }

    [Fact]
    public async Task FirstVisit_WithEmptySessionStorage_LoadsTheGridOnce()
    {
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(FreshLink);
        var hydrate = JSInterop.SetupModule(NavInteropModulePath).Setup<ListPageState?>("sessionGet", _ => true);
        RenderMudProviders();
        var cut = RenderUnderTest<ProbeListPageDeepLinkRestoreTests.RestoreObservingProbeListPage>(_ => { });
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain(RowName(1)));

        await cut.InvokeAsync(() => { hydrate.SetResult(null); });
        await cut.Instance.RestoreApplied.WaitAsync(TimeSpan.FromSeconds(30), Xunit.TestContext.Current.CancellationToken);
        await cut.InvokeAsync(() => { });

        VerifyFetches(Times.Once(), "an empty sessionStorage recovered nothing, so the first load stands");
    }

    [Fact]
    public async Task FirstVisit_WithSessionStorageState_ReloadsOnTheRecoveredState()
    {
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(FreshLink);
        var hydrate = JSInterop.SetupModule(NavInteropModulePath).Setup<ListPageState?>("sessionGet", _ => true);
        RenderMudProviders();
        var cut = RenderUnderTest<ProbeListPageDeepLinkRestoreTests.RestoreObservingProbeListPage>(_ => { });
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain(RowName(1)));

        await cut.InvokeAsync(() => { hydrate.SetResult(new ListPageState { Page = 1, PageSize = 5 }); });
        await cut.Instance.RestoreApplied.WaitAsync(TimeSpan.FromSeconds(30), Xunit.TestContext.Current.CancellationToken);

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain(RowName(6)), TimeSpan.FromSeconds(5));
        _client.Verify(
            c => c.GetPagedAsync(
                It.IsAny<Dictionary<string, (string Operator, string Value)>>(),
                2,
                5,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.AtLeastOnce(),
            "state recovered from sessionStorage still reloads the grid onto it");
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

    private void VerifyFetches(Times times, string because) =>
        _client.Verify(
            c => c.GetPagedAsync(
                It.IsAny<Dictionary<string, (string Operator, string Value)>>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            times,
            because);
}
