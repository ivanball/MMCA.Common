using System.Net;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using MMCA.Common.API.Controllers;

namespace MMCA.Common.API.Tests.Controllers.CursorFilters;

/// <summary>
/// The cursor read takes the same filter dictionary as the paged read: bound from the same query
/// string by the same binder, validated into the same 400, and applied BEFORE the keyset, so every
/// page is a full page of the narrowed set and following the cursor with the same filters walks that
/// set once. Driven over HTTP through <see cref="CursorFilterHost"/>, so the tests compile and
/// run against the action as it is declared today.
/// </summary>
public sealed class EntityControllerBaseCursorFilterTests
{
    private const string Route = "/CursorFilterItems";
    private const string RedFilter = "filters[Category].operator=EQUALS&filters[Category].value=red";
    private const string UnknownPropertyFilter = "filters[NotAColumn].operator=EQUALS&filters[NotAColumn].value=x";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly int[] RedIdsByName = [1, 4, 5, 7];

    private static readonly string[] AllRowsInPagesOfThree = ["1,2,3", "4,5,6", "7,8"];

    // -- The action declares the dictionary the way the paged action does --
    [Fact]
    public void CursorAction_DeclaresTheFilterDictionaryExactlyAsThePagedActionDoes()
    {
        Type controller = typeof(EntityControllerBase<CursorFilterEntity, CursorFilterDTO, int>);
        ParameterInfo paged = FiltersParameterOf(controller, "paged")
            ?? throw new InvalidOperationException("The paged action must declare a filters parameter.");

        ParameterInfo? cursor = FiltersParameterOf(controller, "cursor");

        cursor.Should().NotBeNull("the cursor action must take the filter dictionary the paged and export actions take");
        cursor!.ParameterType.Should().Be(paged.ParameterType);
        cursor.HasDefaultValue.Should().BeTrue("an existing caller that sends no filters must keep compiling and binding");
        cursor.DefaultValue.Should().BeNull();

        ModelBinderAttribute? binder = cursor.GetCustomAttribute<ModelBinderAttribute>();
        binder.Should().NotBeNull("the dictionary is bound from the query string by a model binder, as on the paged action");
        binder!.BinderType.Should().Be(
            paged.GetCustomAttribute<ModelBinderAttribute>()!.BinderType,
            "the dictionary must be bound by the same binder as the paged action's");
    }

    // -- Rows are narrowed before the keyset --
    [Fact]
    public async Task Filter_NarrowsTheCursorPage()
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        PageBody page = await GetPageAsync(host, $"{Route}/cursor?pageSize=50&{RedFilter}");

        page.Items.Select(i => i.Id).Should().Equal([1, 4, 5, 7], "only the red rows match the filter");
        page.Items.Should().OnlyContain(i => i.Category == "red");
        page.NextCursor.Should().BeNull("the narrowed set fits in one page");
    }

    [Fact]
    public async Task FollowingTheCursorWithTheSameFilters_WalksTheNarrowedSetOnce_InFullPages()
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        List<PageBody> pages = await WalkAsync(host, $"sortColumn=Name&pageSize=2&{RedFilter}");

        pages.SelectMany(p => p.Items).Select(i => i.Id).Should().Equal(
            RedIdsByName,
            "every red row comes back once, in (Name, Id) order, with no blue row and none repeated or lost");
        pages.Select(p => p.Items.Count).Should().Equal(
            [2, 2],
            "the filter is applied before the page is taken, so a page is never short because blue rows were dropped from it afterwards");
    }

    [Fact]
    public async Task FollowingTheCursorWithTheSameFilters_Descending_WalksTheNarrowedSetOnce()
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        List<PageBody> pages = await WalkAsync(host, $"sortColumn=Name&sortDirection=desc&pageSize=3&{RedFilter}");

        pages.SelectMany(p => p.Items).Select(i => i.Id).Should().Equal(
            [7, 5, 4, 1],
            "descending by (Name, Id), the red rows only, each once");
    }

    // -- An invalid filter is the paged action's 400 --
    [Fact]
    public async Task InvalidFilter_IsTheSame400ThePagedActionGives()
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        (HttpStatusCode pagedStatus, IReadOnlyList<string> pagedCodes) = await GetFailureAsync(host, $"{Route}/paged?{UnknownPropertyFilter}");
        (HttpStatusCode cursorStatus, IReadOnlyList<string> cursorCodes) = await GetFailureAsync(host, $"{Route}/cursor?{UnknownPropertyFilter}");

        pagedStatus.Should().Be(HttpStatusCode.BadRequest, "the paged action is the reference behaviour");
        pagedCodes.Should().Contain("Filter.Property.NotFound");

        cursorStatus.Should().Be(HttpStatusCode.BadRequest, "a filter the paged action refuses is refused by the cursor action too");
        cursorCodes.Should().Equal(pagedCodes, "the cursor action reports the same errors for the same filter");
    }

    // -- PIN (allowed green today): with no filters the action behaves exactly as today --
    [Fact]
    public async Task NoFilters_WalksEveryRowOnce_AsToday()
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        List<PageBody> pages = await WalkAsync(host, "pageSize=3");

        pages.Select(p => string.Join(',', p.Items.Select(i => i.Id))).Should().Equal(
            AllRowsInPagesOfThree,
            "with no filter dictionary the keyset read pages every row by Id");
    }

    // -- Helpers --
    private static ParameterInfo? FiltersParameterOf(Type controller, string template) =>
        controller.GetMethods()
            .Single(m => m.GetCustomAttribute<HttpGetAttribute>()?.Template == template)
            .GetParameters()
            .SingleOrDefault(p => p.Name == "filters");

    private static async Task<PageBody> GetPageAsync(CursorFilterHost host, string url)
    {
        using HttpResponseMessage response = await host.Client.GetAsync(new Uri(url, UriKind.Relative));
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<PageBody>(body, Web)!;
    }

    /// <summary>Follows the cursor from the first page until the server stops returning one.</summary>
    private static async Task<List<PageBody>> WalkAsync(CursorFilterHost host, string query)
    {
        List<PageBody> pages = [];
        string? cursor = null;

        for (int i = 0; i < 20; i++)
        {
            string url = cursor is null
                ? $"{Route}/cursor?{query}"
                : $"{Route}/cursor?{query}&cursor={Uri.EscapeDataString(cursor)}";

            PageBody page = await GetPageAsync(host, url);
            pages.Add(page);

            cursor = page.NextCursor;
            if (cursor is null)
            {
                return pages;
            }
        }

        throw new InvalidOperationException("The cursor walk did not terminate.");
    }

    private static async Task<(HttpStatusCode Status, IReadOnlyList<string> Codes)> GetFailureAsync(CursorFilterHost host, string url)
    {
        using HttpResponseMessage response = await host.Client.GetAsync(new Uri(url, UriKind.Relative));
        string body = await response.Content.ReadAsStringAsync();

        if (response.StatusCode == HttpStatusCode.OK)
        {
            return (response.StatusCode, []);
        }

        using var document = JsonDocument.Parse(body);
        List<string> codes = [];
        if (document.RootElement.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement error in errors.EnumerateArray())
            {
                if (error.TryGetProperty("code", out JsonElement code))
                {
                    codes.Add(code.GetString() ?? string.Empty);
                }
            }
        }

        return (response.StatusCode, codes);
    }

    /// <summary>The wire shape of one keyset page.</summary>
    /// <param name="Items">The rows of the page.</param>
    /// <param name="NextCursor">The cursor of the next page, or null on the last page.</param>
    private sealed record PageBody(List<CursorFilterDTO> Items, string? NextCursor);
}
