using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;

namespace MMCA.Common.API.Tests.Controllers.CursorFilters;

/// <summary>
/// The enumeration filter against a real provider: the same query string a grid sends, through the
/// real binder, query service, list pipeline and EF keyset read, translated to SQL by SQLite. Covers
/// the two storage forms an enumeration column takes (the provider's default integer, and the member
/// name as text through a value conversion) plus a nullable integer column, so the question the
/// in-memory LINQ tests cannot answer, whether the predicate translates, is answered per form. The
/// assertion is always the returned ids. Rows and their values: <see cref="CursorFilterHost.Rows"/>.
/// </summary>
public sealed class EnumerationFilterProviderTests
{
    private const string Route = "/CursorFilterItems";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        // Reads an enumeration written as its name or as its number, whichever the host emits.
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly int[] DraftOrReviewIds = [1, 2, 4, 6, 8];

    /// <summary>
    /// EQUALS, NOT EQUALS and IN on each column through the paged read, which takes filters today, so
    /// these are red for the enumeration strategy alone. Values are names in mixed casing.
    /// </summary>
    [Theory]
    [InlineData("Priority", "EQUALS", "low", "1,4,7")]
    [InlineData("Priority", "NOT EQUALS", "Low", "2,3,5,6,8")]
    [InlineData("Priority", "IN", "LOW,High", "1,3,4,6,7")]
    [InlineData("Stage", "EQUALS", "done", "3,5,7")]
    [InlineData("Stage", "NOT EQUALS", "Draft", "2,3,4,5,7")]
    [InlineData("Stage", "IN", "draft,REVIEW", "1,2,4,6,8")]
    [InlineData("Severity", "EQUALS", "High", "4,8")]
    [InlineData("Severity", "IN", "low,Medium", "2,3,6,7")]
    public async Task Paged_EnumerationFilter_ReturnsTheMatchingRows(string column, string op, string value, string expectedIds)
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        List<int> ids = await GetIdsAsync(host, $"{Route}/paged?pageSize=50&{Filter(column, op, value)}");

        ids.Should().BeEquivalentTo(
            Ids(expectedIds),
            $"{column} {op} '{value}' must translate to SQL and select exactly those rows");
    }

    /// <summary>
    /// PIN (allowed green today): a string filter through the same paged read and host. It proves the
    /// host's list pipeline reaches SQLite and answers, so the enumeration tests above are red only
    /// because no enumeration strategy exists.
    /// </summary>
    [Fact]
    public async Task Paged_StringFilter_ReachesTheProvider()
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        List<int> ids = await GetIdsAsync(host, $"{Route}/paged?pageSize=50&{Filter("Category", "EQUALS", "red")}");

        ids.Should().BeEquivalentTo([1, 4, 5, 7], "the red rows");
    }

    [Fact]
    public async Task Paged_NullableEnumerationNotEquals_ExcludesThatMember()
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        List<int> ids = await GetIdsAsync(host, $"{Route}/paged?pageSize=50&{Filter("Severity", "NOT EQUALS", "low")}");

        // Whether the null rows (1, 5) are kept is not pinned either way.
        ids.Should().Contain([3, 4, 7, 8], "rows whose Severity is a different member are kept");
        ids.Should().NotContain([2, 6], "the rows whose Severity is Low are excluded");
    }

    [Fact]
    public async Task Paged_UnknownMemberName_Is400()
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        using HttpResponseMessage response = await host.Client.GetAsync(
            new Uri($"{Route}/paged?{Filter("Stage", "EQUALS", "Archived")}", UriKind.Relative));
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("Filter.Value.Invalid", "an unknown member name is a bad value on a filterable column");
    }

    /// <summary>
    /// The text-stored column through the cursor read: red today for both items (the cursor action
    /// takes no filters yet, and no enumeration strategy exists).
    /// </summary>
    [Fact]
    public async Task Cursor_TextStoredEnumerationIn_WalksTheNarrowedSetOnce()
    {
        await using CursorFilterHost host = await CursorFilterHost.StartAsync();

        string query = $"pageSize=2&{Filter("Stage", "IN", "Draft,Review")}";
        List<int> ids = [];
        List<int> pageSizes = [];
        string? cursor = null;

        for (int i = 0; i < 20; i++)
        {
            string url = cursor is null
                ? $"{Route}/cursor?{query}"
                : $"{Route}/cursor?{query}&cursor={Uri.EscapeDataString(cursor)}";

            PageBody page = await GetPageAsync(host, url);
            ids.AddRange(page.Items.Select(item => item.Id));
            pageSizes.Add(page.Items.Count);

            cursor = page.NextCursor;
            if (cursor is null)
            {
                break;
            }
        }

        ids.Should().Equal(DraftOrReviewIds, "the Draft and Review rows, by Id, each once");
        pageSizes.Should().Equal([2, 2, 1], "the filter narrows before the keyset, so every page but the last is full");
    }

    // -- Helpers --
    private static string Filter(string column, string op, string value) =>
        $"filters[{column}].operator={Uri.EscapeDataString(op)}&filters[{column}].value={Uri.EscapeDataString(value)}";

    private static int[] Ids(string csv) =>
        [.. csv.Split(',').Select(id => int.Parse(id, CultureInfo.InvariantCulture))];

    private static async Task<List<int>> GetIdsAsync(CursorFilterHost host, string url) =>
        [.. (await GetPageAsync(host, url)).Items.Select(item => item.Id)];

    private static async Task<PageBody> GetPageAsync(CursorFilterHost host, string url)
    {
        using HttpResponseMessage response = await host.Client.GetAsync(new Uri(url, UriKind.Relative));
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<PageBody>(body, Web)!;
    }

    /// <summary>The wire shape shared by a paged and a keyset page, as far as these tests read it.</summary>
    /// <param name="Items">The rows of the page.</param>
    /// <param name="NextCursor">The cursor of the next page (keyset only), or null.</param>
    private sealed record PageBody(List<CursorFilterDTO> Items, string? NextCursor);
}
