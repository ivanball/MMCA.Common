using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Tests.Shared.Persistence;

/// <summary>
/// The filters a client sends on an enumeration column (EQUALS, a comma-separated IN and IS EMPTY, by
/// member name), run on a REAL server through the registered <c>IEntityQueryService</c>: once as the paged
/// list read and once as the cursor read. The predicate has to translate on a column stored as an integer
/// and on one stored as text through a value conversion, which only the provider decides; SQLite accepting
/// it says nothing about SQL Server or PostgreSQL.
/// </summary>
/// <remarks>
/// Every case returns more rows than the page size or is asserted by its exact keys, so a filter that is
/// dropped, applied after the page is taken, or compared in the wrong storage form changes the result.
/// </remarks>
public abstract class EnumerationFilterTestsBase(EnumerationFilterHostFixture fixture)
{
    private const int PageSize = 2;

    /// <summary>Filter key, operator, value sent by the client, and the ids of the rows it must return.</summary>
    public static TheoryData<string, string, string, int[]> Cases => new()
    {
        // Stored as an integer.
        { nameof(FilterTicketDTO.Priority), "EQUALS", "high", [3, 6] },
        { nameof(FilterTicketDTO.Priority), "IN", "low, HIGH", [1, 3, 4, 6, 7] },
        { nameof(FilterTicketDTO.Severity), "EQUALS", "High", [4, 8] },
        { nameof(FilterTicketDTO.Severity), "IN", "Low,Medium", [2, 3, 6, 7] },
        { nameof(FilterTicketDTO.Severity), "IS EMPTY", string.Empty, [1, 5] },

        // Stored as text.
        { nameof(FilterTicketDTO.Stage), "EQUALS", "done", [3, 5, 7] },
        { nameof(FilterTicketDTO.Stage), "IN", "Draft,review", [1, 2, 4, 6, 8] },
        { nameof(FilterTicketDTO.Outcome), "EQUALS", "Draft", [4, 8] },
        { nameof(FilterTicketDTO.Outcome), "IN", "Done, Review", [3, 5, 6] },
        { nameof(FilterTicketDTO.Outcome), "IS EMPTY", string.Empty, [1, 2, 7] },
    };

    /// <summary>Gets the type name the engine reports for an integer column.</summary>
    protected abstract string IntegerColumnType { get; }

    /// <summary>Gets the type name the engine reports for a text column.</summary>
    protected abstract string TextColumnType { get; }

    // The two storage forms are what the cases below are about, so the server's own answer is asserted.
    [Fact]
    public async Task TheColumns_AreStoredAsAnIntegerAndAsText()
    {
        var ct = TestContext.Current.CancellationToken;

        (await fixture.ReadColumnTypeAsync(nameof(FilterTicket.Priority), ct)).Should().Be(IntegerColumnType);
        (await fixture.ReadColumnTypeAsync(nameof(FilterTicket.Severity), ct)).Should().Be(IntegerColumnType);
        (await fixture.ReadColumnTypeAsync(nameof(FilterTicket.Stage), ct)).Should().Be(TextColumnType);
        (await fixture.ReadColumnTypeAsync(nameof(FilterTicket.Outcome), ct)).Should().Be(TextColumnType);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task PagedRead_ReturnsTheMatchingRows_AndCountsThem(string column, string op, string value, int[] expectedIds)
    {
        ArgumentNullException.ThrowIfNull(expectedIds);
        await using var scope = fixture.Services.CreateAsyncScope();
        var queryService = scope.ServiceProvider.GetRequiredService<IEntityQueryService<FilterTicket, FilterTicketDTO, int>>();

        List<int> ids = [];
        for (var page = 1; page <= PageCount(expectedIds); page++)
        {
            var result = await queryService.GetAllAsync(
                new()
                {
                    Filters = Filter(column, op, value),
                    SortColumn = nameof(FilterTicketDTO.Id),
                    SortDirection = "asc",
                    PageNumber = page,
                    PageSize = PageSize,
                },
                TestContext.Current.CancellationToken);

            result.IsSuccess.Should().BeTrue("the filter is valid: {0}", string.Join("; ", result.Errors.Select(e => e.Message)));
            result.Value!.PaginationMetadata.TotalItemCount.Should().Be(expectedIds.Length, "the total counts the filtered rows");
            ids.AddRange(result.Value.Items.Cast<FilterTicketDTO>().Select(t => t.Id));
        }

        ids.Should().Equal(expectedIds);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CursorRead_ReturnsTheMatchingRows_InFullPages(string column, string op, string value, int[] expectedIds)
    {
        ArgumentNullException.ThrowIfNull(expectedIds);
        await using var scope = fixture.Services.CreateAsyncScope();
        var queryService = scope.ServiceProvider.GetRequiredService<IEntityQueryService<FilterTicket, FilterTicketDTO, int>>();

        List<int[]> pages = [];
        string? cursor = null;
        do
        {
            var request = new KeysetPageRequest(PageSize, nameof(FilterTicketDTO.Id), descending: false, cursor)
            {
                Filters = Filter(column, op, value),
            };
            var result = await queryService.GetPageByCursorAsync(request, cancellationToken: TestContext.Current.CancellationToken);

            result.IsSuccess.Should().BeTrue("the filter is valid: {0}", string.Join("; ", result.Errors.Select(e => e.Message)));
            pages.Add([.. result.Value!.Items.Select(t => t.Id)]);
            cursor = result.Value.NextCursor;
        }
        while (cursor is not null && pages.Count <= expectedIds.Length);

        pages.SelectMany(p => p).Should().Equal(expectedIds);
        pages.Should().HaveCount(PageCount(expectedIds), "every page is a full page of the narrowed set");
    }

    private static int PageCount(int[] expectedIds) => (expectedIds.Length + PageSize - 1) / PageSize;

    private static Dictionary<string, (string Operator, string Value)> Filter(string column, string op, string value) =>
        new(StringComparer.OrdinalIgnoreCase) { [column] = (op, value) };
}
