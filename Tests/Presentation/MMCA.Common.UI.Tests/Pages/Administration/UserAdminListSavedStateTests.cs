using System.Globalization;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Components.Lists;
using MMCA.Common.UI.Pages.Administration;
using MMCA.Common.UI.Services;
using MMCA.Common.UI.Services.Administration;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using TestUser = MMCA.Common.UI.Tests.Pages.Administration.UserAdminListTests.TestUser;

namespace MMCA.Common.UI.Tests.Pages.Administration;

/// <summary>
/// What the users list shows when the reader comes back to it, over 36 accounts of which 12 match
/// "smith": the saved search on a phone that opens the list cold, the app's own phone filter after
/// opening an account and returning, and the search, often an email address, which never enters the page
/// address.
/// </summary>
public sealed class UserAdminListSavedStateTests : BunitTestBase
{
    private const string Route = "/users";
    private const string Term = "smith";
    private const string SignedInKey = "ActiveSessionCount";

    private static readonly IReadOnlyList<TestUser> Accounts =
    [
        .. Enumerable.Range(1, 36).Select(n => new TestUser(
            n,
            string.Create(CultureInfo.InvariantCulture, $"{(n % 3 == 0 ? Term : "user")}{n:D2}@example.com"),
            "Member",
            Locked: false)),
    ];

    // Every FetchPage call: the filter bag, copied, and the paging and sort asked for.
    private readonly List<FetchCall> _calls = [];

    // Answers the tab's sessionStorage read. Before the first answer an opened list waits for one; after
    // it, each later read gets the last answer at once.
    private readonly Func<ListPageState?, object> _answerStorage;

    // What the browser answers a new viewport subscription with; null never answers.
    private Breakpoint? _breakpoint = Breakpoint.Xs;

    public UserAdminListSavedStateTests()
    {
        Services.AddSingleton(Mock.Of<IUserAdminActionsUIService>());
        Services.AddSingleton(Mock.Of<IAppDialogService>());

        var viewport = new Mock<IBrowserViewportService>();
        viewport
            .Setup(v => v.SubscribeAsync(It.IsAny<IBrowserViewportObserver>(), It.IsAny<bool>()))
            .Returns((IBrowserViewportObserver observer, bool _) => _breakpoint is { } breakpoint
                ? observer.NotifyBrowserViewportChangeAsync(new BrowserViewportEventArgs(
                    observer.Id, new BrowserWindowSize { Width = 390, Height = 844 }, breakpoint, isImmediate: true))
                : Task.CompletedTask);
        Services.AddSingleton(viewport.Object);

        _answerStorage = JSInterop.SetupModule("./_content/MMCA.Common.UI/nav-interop.js")
            .Setup<ListPageState?>("sessionGet", "mmca.lps:" + Route)
            .SetResult;
        ConfigureDataGridListPageHost(stubViewport: false);
    }

    private sealed record FetchCall(
        Dictionary<string, (string Operator, string Value)> Filters, int Page, int PageSize, string? SortColumn);

    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    private ListPageStateService State => Services.GetRequiredService<ListPageStateService>();

    // -- A phone opens the list cold, with a search saved in the tab --
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnAPhone_ColdOpenWithASavedSearch_ShowsTheMatchingCards(bool storageAnswersAfterTheCards)
    {
        var cut = await OpenColdWithASavedSearchAsync(storageAnswersAfterTheCards);

        await EventuallyAsync(() => CardEmails(cut).Should().HaveCount(10).And.OnlyContain(
            email => email.Contains(Term, StringComparison.Ordinal), "the search box says the list is filtered"));
        SearchText(cut).Should().Be(Term, "the reader must see what the cards are filtered by");
    }

    [Fact]
    public async Task OnAPhone_ColdOpenWithASavedSearch_KeepsLoadingUntilEveryMatchIsShown()
    {
        var cut = await OpenColdWithASavedSearchAsync(storageAnswersAfterTheCards: true);

        // The reader scrolls to the end of the cards, as often as the list offers more.
        for (var i = 0; i < 10; i++)
        {
            var list = cut.FindComponent<MobileInfiniteScrollList<TestUser>>();
            await list.InvokeAsync(list.Instance.OnSentinelVisible);
            await Task.Delay(50, Xunit.TestContext.Current.CancellationToken);
        }

        await EventuallyAsync(() => CardEmails(cut).Should().Equal(
            Accounts.Where(a => a.Email.Contains(Term, StringComparison.Ordinal)).Select(a => a.Email)));
    }

    [Fact]
    public async Task OnAPhone_ColdOpenWithNothingSaved_FetchesOnceForTheCards()
    {
        Navigation.NavigateTo(Route);
        var cut = RenderList();
        await EventuallyAsync(() => CardEmails(cut).Should().HaveCount(10));

        await AnswerSessionAsync(cut, null);

        _calls.Should().ContainSingle("the desktop grid never shows on a phone, so it must not fetch");
    }

    [Fact]
    public async Task UntilTheViewportAnswers_NoLayoutRenders_AndNothingIsFetched()
    {
        _breakpoint = null;
        Navigation.NavigateTo(Route);

        var cut = RenderList();
        await AnswerSessionAsync(cut, null);

        cut.FindComponents<MudDataGrid<TestUser>>().Count.Should().Be(0, "the list does not know yet that it is not on a phone");
        cut.FindComponents<MobileInfiniteScrollList<TestUser>>().Count.Should().Be(0);
        _calls.Should().BeEmpty();
    }

    [Fact]
    public async Task OnAPhone_ALinkToTheOpenListWithAnotherSearch_ReloadsTheCards()
    {
        Navigation.NavigateTo(Route);
        var cut = RenderList();
        await AnswerSessionAsync(cut, null);
        await EventuallyAsync(() => CardEmails(cut).Should().HaveCount(10));

        await cut.InvokeAsync(() => Navigation.NavigateTo(Route + "?q=" + Term));

        await EventuallyAsync(() => CardEmails(cut).Should().HaveCount(10).And.OnlyContain(
            email => email.Contains(Term, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task OnADesktop_ColdOpenWithASavedSearch_ShowsTheMatchingRows()
    {
        _breakpoint = Breakpoint.Lg;
        Navigation.NavigateTo(Route);
        var cut = RenderList();

        await AnswerSessionAsync(cut, SavedSearch());

        await EventuallyAsync(() => RowEmails(cut).Should().HaveCount(10).And.OnlyContain(
            email => email.Contains(Term, StringComparison.Ordinal)));
        SearchText(cut).Should().Be(Term);
    }

    // -- The app's own phone filter --
    [Fact]
    public async Task OnAPhone_TheAppsFilterAndTheSearch_SurviveOpeningAnAccountAndComingBack()
    {
        Navigation.NavigateTo(Route);
        var page = RenderAppPage();
        await AnswerSessionAsync(page, null);
        await SearchAsync(page, Term);
        await ChooseSignedInAsync(page, "yes");
        await EventuallyAsync(() => _calls[^1].Filters.Should().ContainKey(SignedInKey).And.ContainKey("Email"));
        await EventuallyAsync(() => SavedSearchText.Should().Be(Term, "the premise: the list remembers the search when the reader leaves"));

        page = await OpenAnAccountAndComeBackAsync();

        await EventuallyAsync(() => _calls.Should().NotBeEmpty().And.OnlyContain(
            call => call.Filters.ContainsKey(SignedInKey) && call.Filters.ContainsKey("Email"),
            "the cards must be filtered as they were left"));
        SignedInChoice(page).Should().Be("yes", "the filter control must show what the cards are filtered by");
    }

    [Fact]
    public async Task OnAPhone_TheAppsFilter_SurvivesAReloadOfTheTab()
    {
        Navigation.NavigateTo(Route);
        var page = RenderAppPage();
        await AnswerSessionAsync(page, null);
        await ChooseSignedInAsync(page, "no");
        var stored = State.GetState(Route);
        var left = Navigation.Uri;

        // A reload starts with nothing in memory; only sessionStorage still holds the saved state.
        await DisposeComponentsAsync();
        await State.ClearAsync();
        _calls.Clear();
        Navigation.NavigateTo(left);
        _answerStorage(stored);
        page = RenderAppPage();

        await EventuallyAsync(() => _calls.Should().NotBeEmpty());
        await EventuallyAsync(() =>
            _calls[^1].Filters.Should().ContainKey(SignedInKey).WhoseValue.Should().Be(("=", "0")));
        await EventuallyAsync(() => SignedInChoice(page).Should().Be("no"));
    }

    [Fact]
    public async Task OnAPhone_TheAppsFilterClearedBeforeLeaving_StaysCleared()
    {
        Navigation.NavigateTo(Route);
        var page = RenderAppPage();
        await AnswerSessionAsync(page, null);
        await ChooseSignedInAsync(page, "yes");
        await ChooseSignedInAsync(page, string.Empty);

        page = await OpenAnAccountAndComeBackAsync();

        await EventuallyAsync(() => _calls.Should().NotBeEmpty().And.OnlyContain(
            call => !call.Filters.ContainsKey(SignedInKey)));
        SignedInChoice(page).Should().BeEmpty();
    }

    // -- The page address --
    [Theory]
    [InlineData(Breakpoint.Lg)]
    [InlineData(Breakpoint.Xs)]
    public async Task ASearch_NeverEntersTheAddressOrTheHistory(Breakpoint breakpoint)
    {
        _breakpoint = breakpoint;
        Navigation.NavigateTo(Route);
        var cut = RenderList();
        await AnswerSessionAsync(cut, null);

        await SearchAsync(cut, "smith03@example.com");

        await EventuallyAsync(() => SavedSearchText.Should().Be("smith03@example.com", "the tab still remembers it"));
        Navigation.History.Select(entry => entry.Uri).Should().NotContain(
            uri => uri.Contains("smith03", StringComparison.Ordinal), "an email address must not stay in the browser history");
    }

    [Fact]
    public async Task AnAddressWithTheListsPagingOnly_RestoresTheSearchTheTabSaved()
    {
        _breakpoint = Breakpoint.Lg;
        State.SaveState(Route, SavedSearch() with { PageSize = 5, Page = 1 });
        Navigation.NavigateTo(Route + "?p=1&ps=5");

        var cut = RenderList();
        await AnswerSessionAsync(cut, null);

        await EventuallyAsync(() => RowEmails(cut).Should().Equal(
            ["smith18@example.com", "smith21@example.com", "smith24@example.com", "smith27@example.com", "smith30@example.com"],
            "the second page of the matches, five a page"));
        SearchText(cut).Should().Be(Term);
    }

    [Theory]
    [InlineData(Breakpoint.Lg)]
    [InlineData(Breakpoint.Xs)]
    public async Task AnOldLinkWithASearch_IsHonored_ThenDroppedFromTheAddress(Breakpoint breakpoint)
    {
        _breakpoint = breakpoint;
        Navigation.NavigateTo(Route + "?q=" + Term);

        var cut = RenderList();
        await AnswerSessionAsync(cut, null);

        await EventuallyAsync(() => _calls.Should().NotBeEmpty().And.OnlyContain(call => call.Filters.ContainsKey("Email")));
        SearchText(cut).Should().Be(Term);
        await EventuallyAsync(() => new Uri(Navigation.Uri).Query.Should().NotContain(Term));
        SavedSearchText.Should().Be(Term, "Back and refresh restore it from the tab");
    }

    // -- Helpers --
    private string? SavedSearchText => State.GetState(Route)?.Filters.GetValueOrDefault("search");

    private static ListPageState SavedSearch() =>
        new() { PageSize = 10, Filters = new Dictionary<string, string>(StringComparer.Ordinal) { ["search"] = Term } };

    private static List<string> CardEmails(IRenderedComponent<IComponent> cut) =>
        [.. cut.FindAll(".mud-card .mud-typography-subtitle2").Select(e => e.TextContent.Trim())];

    private static List<string> RowEmails(IRenderedComponent<IComponent> cut) =>
        [.. cut.FindAll("td a[href^='/users/']").Select(e => e.TextContent.Trim())];

    private static string? SearchText(IRenderedComponent<IComponent> cut) =>
        cut.Find("input[placeholder='Search by email...']").GetAttribute("value");

    private static string? SignedInChoice(IRenderedComponent<IComponent> cut) =>
        cut.Find("#signed-in").GetAttribute("value");

    private static Task ChooseSignedInAsync(IRenderedComponent<IComponent> cut, string choice) =>
        cut.Find("#signed-in").ChangeAsync(new ChangeEventArgs { Value = choice });

    // The box is debounced: wait for the fetch the typed text leads to.
    private async Task SearchAsync(IRenderedComponent<IComponent> cut, string text)
    {
        await cut.Find("input[placeholder='Search by email...']").InputAsync(new ChangeEventArgs { Value = text });
        await EventuallyAsync(() => _calls.Should().Contain(
            call => call.Filters.ContainsKey("Email") && call.Filters["Email"].Value == text));
    }

    private async Task AnswerSessionAsync(IRenderedComponent<IComponent> cut, ListPageState? stored)
    {
        await cut.InvokeAsync(() => _answerStorage(stored));
        await cut.InvokeAsync(() => { });
    }

    private async Task<IRenderedComponent<UserAdminList<TestUser>>> OpenColdWithASavedSearchAsync(bool storageAnswersAfterTheCards)
    {
        Navigation.NavigateTo(Route);
        if (!storageAnswersAfterTheCards)
        {
            _answerStorage(SavedSearch());
            return RenderList();
        }

        var cut = RenderList();
        await EventuallyAsync(() => CardEmails(cut).Should().HaveCount(10, "the premise: the cards loaded before the storage answered"));
        await AnswerSessionAsync(cut, SavedSearch());
        await EventuallyAsync(() => SavedSearchText.Should().Be(Term));
        return cut;
    }

    private async Task<IRenderedComponent<AppUsersPage>> OpenAnAccountAndComeBackAsync()
    {
        var left = Navigation.Uri;
        Navigation.NavigateTo("/users/3");
        await DisposeComponentsAsync();
        _calls.Clear();
        Navigation.NavigateTo(left);
        _answerStorage(State.GetState(Route));
        return RenderAppPage();
    }

    private IRenderedComponent<UserAdminList<TestUser>> RenderList()
    {
        RenderMudProviders();
        return RenderUnderTest<UserAdminList<TestUser>>(p => p
            .Add(x => x.DetailHref, DetailHref)
            .Add(x => x.Sortable, true)
            .Add(x => x.FetchPage, FetchPage));
    }

    private IRenderedComponent<AppUsersPage> RenderAppPage()
    {
        RenderMudProviders();
        return RenderUnderTest<AppUsersPage>(p => p.Add(x => x.FetchPage, FetchPage));
    }

    private static string DetailHref(TestUser user) => string.Create(CultureInfo.InvariantCulture, $"/users/{user.Id}");

    private Task<Result<(IReadOnlyList<TestUser> Items, int TotalItems)>> FetchPage(
        Dictionary<string, (string Operator, string Value)> filters,
        int pageNumber,
        int pageSize,
        string? sortColumn,
        string? sortDirection,
        CancellationToken cancellationToken)
    {
        _calls.Add(new FetchCall(new Dictionary<string, (string Operator, string Value)>(filters, StringComparer.Ordinal), pageNumber, pageSize, sortColumn));
        var matches = Accounts
            .Where(a => !filters.TryGetValue("Email", out var email) || a.Email.Contains(email.Value, StringComparison.OrdinalIgnoreCase))
            .ToList();
        IReadOnlyList<TestUser> page = [.. matches.Skip((pageNumber - 1) * pageSize).Take(pageSize)];
        return Task.FromResult(Result.Success<(IReadOnlyList<TestUser> Items, int TotalItems)>((page, matches.Count)));
    }

    /// <summary>
    /// An app's users page around the shared list, with one phone filter of its own kept in a private
    /// field: yes, no, or empty for no choice.
    /// </summary>
    private sealed class AppUsersPage : ComponentBase
    {
        private const string FilterName = "signedIn";

        private UserAdminList<TestUser>? _list;
        private string _signedIn = string.Empty;

        [Parameter]
        public Func<Dictionary<string, (string Operator, string Value)>, int, int, string?, string?, CancellationToken,
            Task<Result<(IReadOnlyList<TestUser> Items, int TotalItems)>>> FetchPage
        { get; set; } = default!;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<UserAdminList<TestUser>>(0);
            builder.AddComponentParameter(1, nameof(UserAdminList<>.DetailHref), (Func<TestUser, string>)DetailHref);
            builder.AddComponentParameter(2, nameof(UserAdminList<>.FetchPage), FetchPage);
            builder.AddComponentParameter(3, nameof(UserAdminList<>.MobileFilters), (RenderFragment)BuildFilter);
            builder.AddComponentParameter(4, nameof(UserAdminList<>.InjectMobileFilters), (Action<Dictionary<string, (string Operator, string Value)>>)Inject);
            builder.AddComponentParameter(5, nameof(UserAdminList<>.SaveMobileFilters), (Action<Dictionary<string, string>>)Save);
            builder.AddComponentParameter(6, nameof(UserAdminList<>.RestoreMobileFilters), (Action<IReadOnlyDictionary<string, string>>)Restore);
            builder.AddComponentReferenceCapture(7, list => _list = (UserAdminList<TestUser>)list);
            builder.CloseComponent();
        }

        private void BuildFilter(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "input");
            builder.AddAttribute(1, "id", "signed-in");
            builder.AddAttribute(2, "value", _signedIn);
            builder.AddAttribute(3, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, OnChangedAsync));
            builder.CloseElement();
        }

        private Task OnChangedAsync(ChangeEventArgs args)
        {
            _signedIn = args.Value?.ToString() ?? string.Empty;
            return _list!.ReloadAsync();
        }

        private void Inject(Dictionary<string, (string Operator, string Value)> filters)
        {
            if (_signedIn.Length > 0)
            {
                filters[SignedInKey] = (_signedIn == "yes" ? ">" : "=", "0");
            }
        }

        private void Save(Dictionary<string, string> filters)
        {
            if (_signedIn.Length > 0)
            {
                filters[FilterName] = _signedIn;
            }
        }

        private void Restore(IReadOnlyDictionary<string, string> filters) =>
            _signedIn = filters.GetValueOrDefault(FilterName) ?? string.Empty;
    }
}
