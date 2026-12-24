using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.API.Tests.Controllers.StoredColumns;

/// <summary>
/// A sort column, filter or lookup name can be part of the response and a real member of the entity and
/// still have no column behind it: a calculated property, an ignored one, a collection, a whole owned
/// value object. The query cannot be translated, and the caller named it, so the answer is the 400 an
/// unknown name gets, on every read. A member that IS stored, whatever its CLR shape, and an entry of
/// the server-written map keep working.
/// </summary>
public sealed class UnstoredColumnReadTests(ColumnOrderHost host) : IClassFixture<ColumnOrderHost>
{
    private const string Route = "/ColumnOrders";

    private static readonly int[] ByName = [2, 3, 1];

    // The reads that take a sort column and filters.
    private static readonly string[] ListReads = ["paged", "export", "cursor"];

    // Not stored, by kind: calculated (number, flag), ignored, collection, whole owned value object.
    private static readonly string[] UnstoredMembers = ["subtotal", "isGuest", "note", "orderLines", "shipTo"];

    public static TheoryData<string, string> UnstoredSorts => new MatrixTheoryData<string, string>(ListReads, UnstoredMembers);

    public static TheoryData<string, string, string, string> UnstoredFilters()
    {
        TheoryData<string, string, string, string> data = [];
        foreach (string read in ListReads)
        {
            data.Add(read, "isGuest", "IS", "true");
            data.Add(read, "subtotal", "GREATER THAN", "30");
            data.Add(read, "note", "CONTAINS", "x");

            // A second filter on the same member, under the alias a grid sends.
            data.Add(read, "isGuest~2", "IS", "true");
        }

        return data;
    }

    public static TheoryData<string, string> StoredSorts => new MatrixTheoryData<string, string>(
        ListReads,
        ["title", "reference", "quantity", "parentId", "contact"]);

    public static TheoryData<string, string, string, string> StoredFilters()
    {
        TheoryData<string, string, string, string> data = [];
        foreach (string read in ListReads)
        {
            data.Add(read, "reference", "EQUALS", "bravo");
            data.Add(read, "quantity", "EQUALS", "20");
            data.Add(read, "parentId", "EQUALS", "20");
            data.Add(read, "contact", "EQUALS", "bravo@example.com");

            // Server-written: a path into the owned address.
            data.Add(read, "city", "EQUALS", "bravo");
        }

        // Server-written: an expression. The cursor read does not take one.
        data.Add("paged", "fullLabel", "CONTAINS", "bravo x");
        data.Add("export", "fullLabel", "CONTAINS", "bravo x");
        return data;
    }

    // -- Refused: the same answer as an unknown column --
    [Theory]
    [MemberData(nameof(UnstoredSorts))]
    public async Task SortByAMemberTheDatabaseDoesNotStore_IsTheUnknownColumns400(string read, string column)
    {
        var unknown = await SendAsync($"{Route}/{read}?sortColumn=unknown");
        unknown.Status.Should().Be(HttpStatusCode.BadRequest, "the unknown column is the reference");

        var answer = await SendAsync($"{Route}/{read}?sortColumn={column}");

        answer.Status.Should().Be(HttpStatusCode.BadRequest, answer.Body);
        answer.ErrorCodes.Should().Equal(unknown.ErrorCodes).And.Equal(Error.InvalidEntityField.Code);
    }

    [Theory]
    [MemberData(nameof(UnstoredFilters))]
    public async Task FilterOnAMemberTheDatabaseDoesNotStore_IsTheUnknownColumns400(string read, string key, string op, string value)
    {
        var unknown = await SendAsync($"{Route}/{read}?{Filter("unknown", op, value)}");
        unknown.Status.Should().Be(HttpStatusCode.BadRequest, "the unknown column is the reference");

        var answer = await SendAsync($"{Route}/{read}?{Filter(key, op, value)}");

        answer.Status.Should().Be(HttpStatusCode.BadRequest, answer.Body);
        answer.ErrorCodes.Should().Equal(unknown.ErrorCodes).And.Equal("Filter.Property.NotFound");
    }

    [Theory]
    [InlineData("subtotal")]
    [InlineData("isGuest")]
    [InlineData("note")]
    [InlineData("orderLines")]
    [InlineData("shipTo")]
    [InlineData("fullLabel")] // The map's entry is for sorting and filtering; the lookup reads the calculated member.
    public async Task LookupByAMemberTheDatabaseDoesNotStore_IsTheUnknownColumns400(string nameProperty)
    {
        var unknown = await SendAsync($"{Route}/lookup?nameProperty=unknown");
        unknown.Status.Should().Be(HttpStatusCode.BadRequest, "the unknown column is the reference");

        var answer = await SendAsync($"{Route}/lookup?nameProperty={nameProperty}");

        answer.Status.Should().Be(HttpStatusCode.BadRequest, answer.Body);
        answer.ErrorCodes.Should().Equal(unknown.ErrorCodes).And.Equal(Error.InvalidEntityField.Code);
    }

    // -- The read with no page number, which no action exposes with a sort --
    [Fact]
    public async Task UnpagedRead_SortAndFilterOnUnstoredMembers_FailsValidationWithBothErrors()
    {
        var result = await host.QueryService.GetAllAsync(
            new()
            {
                SortColumn = "Subtotal",
                Filters = new() { ["IsGuest"] = ("IS", "true") },
            },
            TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Select(e => e.Code).Should().BeEquivalentTo(Error.InvalidEntityField.Code, "Filter.Property.NotFound");
        result.Errors.Should().OnlyContain(e => e.Type == ErrorType.Validation);
    }

    // -- Controls: green before the fix, and they must stay green --
    [Theory]
    [MemberData(nameof(StoredSorts))]
    public async Task SortByAStoredMember_OrdersTheRows(string read, string column) =>
        (await ReadIdsAsync($"{Route}/{read}?sortColumn={column}")).Should().Equal(ByName);

    [Theory]
    [InlineData("paged", "city")]
    [InlineData("export", "city")]
    [InlineData("paged", "fullLabel")]
    [InlineData("export", "fullLabel")]
    public async Task SortByAnEntryOfTheServerWrittenMap_OrdersTheRows(string read, string column) =>
        (await ReadIdsAsync($"{Route}/{read}?sortColumn={column}")).Should().Equal(ByName);

    [Theory]
    [MemberData(nameof(StoredFilters))]
    public async Task FilterOnAStoredMemberOrAMapEntry_NarrowsTheRows(string read, string key, string op, string value) =>
        (await ReadIdsAsync($"{Route}/{read}?{Filter(key, op, value)}")).Should().Equal(3);

    [Theory]
    [InlineData("paged")]
    [InlineData("export")]
    [InlineData("cursor")]
    public async Task FilterOnACollection_IsA400(string read) =>
        (await SendAsync($"{Route}/{read}?{Filter("orderLines", "EQUALS", "1")}")).Status.Should().Be(HttpStatusCode.BadRequest);

    [Theory]
    [InlineData("title")]
    [InlineData("reference")]
    [InlineData("quantity")]
    [InlineData("parentId")]
    [InlineData("contact")]
    public async Task LookupByAStoredMember_ListsTheRows(string nameProperty) =>
        (await ReadIdsAsync($"{Route}/lookup?nameProperty={nameProperty}")).Should().Equal(ByName);

    // -- Helpers --
    private static string Filter(string key, string op, string value) =>
        $"filters[{key}].operator={Uri.EscapeDataString(op)}&filters[{key}].value={Uri.EscapeDataString(value)}";

    /// <summary>The ids of the rows in the order they came, from a JSON page or a CSV export.</summary>
    private async Task<List<int>> ReadIdsAsync(string url)
    {
        var answer = await SendAsync(url);
        answer.Status.Should().Be(HttpStatusCode.OK, answer.Body);

        if (url.Contains("/export", StringComparison.Ordinal))
        {
            string[] rows = answer.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            rows[0].Should().StartWith("id,", "the id is the first column of the export");
            return [.. rows[1..].Select(r => int.Parse(r.Split(',')[0], System.Globalization.CultureInfo.InvariantCulture))];
        }

        using var document = JsonDocument.Parse(answer.Body);
        return [.. document.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt32())];
    }

    private async Task<Answer> SendAsync(string url)
    {
        using HttpResponseMessage response = await host.Client.GetAsync(new Uri(url, UriKind.Relative), TestContext.Current.CancellationToken);
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Answer(response.StatusCode, body, response.StatusCode == HttpStatusCode.BadRequest ? CodesOf(body) : []);
    }

    private static List<string> CodesOf(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array
            ? [.. errors.EnumerateArray().Select(e => e.GetProperty("code").GetString() ?? string.Empty)]
            : [];
    }

    private sealed record Answer(HttpStatusCode Status, string Body, IReadOnlyList<string> ErrorCodes);
}
