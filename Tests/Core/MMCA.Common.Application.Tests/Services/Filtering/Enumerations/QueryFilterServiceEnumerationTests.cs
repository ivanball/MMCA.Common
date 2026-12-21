using AwesomeAssertions;
using MMCA.Common.Application.Services.Filtering;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Tests.Services.Filtering.Enumerations;

/// <summary>
/// Filtering on an enumeration column, flat, nullable and at the leaf of a nested path. The value is
/// the member NAME, matched case-insensitively, under the operators the other value-type strategies
/// already speak for equality and set membership: EQUALS, NOT EQUALS and IN (comma-separated). A name
/// the enumeration does not declare is a validation error (a 400 for the caller), never a silent
/// no-match and never a failure at query-build time.
/// </summary>
public sealed class QueryFilterServiceEnumerationTests
{
    private static readonly Dictionary<string, string> EmptyMap = [];

    /// <summary>A server-authored map entry whose LEAF is an enumeration.</summary>
    private static readonly Dictionary<string, string> QueueMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["QueueDefaultStatus"] = "Queue.DefaultStatus",
    };

    private enum TicketStatus
    {
        Open,
        InProgress,
        Closed,
    }

    private sealed class TicketQueue
    {
        public TicketStatus DefaultStatus { get; set; }
    }

    private sealed class Ticket
    {
        public int Number { get; set; }

        public TicketStatus Status { get; set; }

        public TicketStatus? PreviousStatus { get; set; }

        public TicketQueue Queue { get; set; } = new();
    }

    /// <summary>
    /// Five rows. Status: Open, InProgress, Closed, Closed, Open. PreviousStatus: null, Open,
    /// InProgress, Closed, InProgress. Queue.DefaultStatus: Open, Closed, Open, InProgress, Closed.
    /// </summary>
    private static IQueryable<Ticket> Tickets() =>
        new List<Ticket>
        {
            new() { Number = 1, Status = TicketStatus.Open, PreviousStatus = null, Queue = new() { DefaultStatus = TicketStatus.Open } },
            new() { Number = 2, Status = TicketStatus.InProgress, PreviousStatus = TicketStatus.Open, Queue = new() { DefaultStatus = TicketStatus.Closed } },
            new() { Number = 3, Status = TicketStatus.Closed, PreviousStatus = TicketStatus.InProgress, Queue = new() { DefaultStatus = TicketStatus.Open } },
            new() { Number = 4, Status = TicketStatus.Closed, PreviousStatus = TicketStatus.Closed, Queue = new() { DefaultStatus = TicketStatus.InProgress } },
            new() { Number = 5, Status = TicketStatus.Open, PreviousStatus = TicketStatus.InProgress, Queue = new() { DefaultStatus = TicketStatus.Closed } },
        }.AsQueryable();

    private static Dictionary<string, (string Operator, string Value)> One(string property, string op, string value) =>
        new() { [property] = (op, value) };

    private static List<int> Numbers(string property, string op, string value, IReadOnlyDictionary<string, string>? map = null) =>
        QueryFilterService
            .ApplyFilters(Tickets(), One(property, op, value), map ?? EmptyMap, fieldContract: null)
            .Select(t => t.Number)
            .ToList();

    // -- Validation accepts the three operators on a flat, a nullable and a nested enumeration --
    [Theory]
    [InlineData("Status", "EQUALS", "Closed")]
    [InlineData("Status", "NOT EQUALS", "closed")]
    [InlineData("Status", "IN", "Open,Closed")]
    [InlineData("PreviousStatus", "EQUALS", "InProgress")]
    [InlineData("PreviousStatus", "NOT EQUALS", "CLOSED")]
    [InlineData("PreviousStatus", "IN", " open , inprogress ")]
    public void ValidateFilters_EnumerationByName_IsAccepted(string property, string op, string value)
    {
        Result result = QueryFilterService.ValidateFilters<Ticket>(One(property, op, value), EmptyMap, fieldContract: null);

        result.Errors.Should().BeEmpty(
            $"'{op}' with the member name(s) '{value}' on the enumeration '{property}' is a filter the caller may send");
        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void ValidateFilters_NestedPathWhoseLeafIsAnEnumeration_IsAccepted()
    {
        Result result = QueryFilterService.ValidateFilters<Ticket>(One("QueueDefaultStatus", "EQUALS", "Open"), QueueMap, fieldContract: null);

        result.Errors.Should().BeEmpty("the leaf of 'Queue.DefaultStatus' is an enumeration, which is filterable by name");
        result.IsSuccess.Should().BeTrue();
    }

    // -- EQUALS, case-insensitive --
    [Theory]
    [InlineData("Closed")]
    [InlineData("closed")]
    [InlineData("CLOSED")]
    [InlineData("cLoSeD")]
    public void ApplyFilters_EqualsByName_ReturnsOnlyThatMember_IgnoringCase(string value) =>
        Numbers("Status", "EQUALS", value).Should().Equal([3, 4], $"'{value}' names TicketStatus.Closed whatever its casing");

    [Fact]
    public void ApplyFilters_NotEqualsByName_ExcludesThatMember() =>
        Numbers("Status", "NOT EQUALS", "open").Should().Equal([2, 3, 4], "every row whose Status is not Open");

    // -- IN, the any-of operator the other value-type strategies already use --
    [Fact]
    public void ApplyFilters_InOverSeveralNames_ReturnsRowsMatchingAnyOfThem() =>
        Numbers("Status", "IN", " open , InProgress ").Should().Equal([1, 2, 5], "IN is any-of over the comma-separated names, trimmed");

    // -- Nullable enumeration --
    [Fact]
    public void ApplyFilters_NullableEnumerationEqualsByName_ReturnsOnlyThatMember() =>
        Numbers("PreviousStatus", "EQUALS", "closed").Should().Equal([4], "only row 4 has PreviousStatus Closed; a null never equals a member");

    [Fact]
    public void ApplyFilters_NullableEnumerationNotEqualsByName_ExcludesThatMember()
    {
        List<int> numbers = Numbers("PreviousStatus", "NOT EQUALS", "Closed");

        // Whether the null row (1) is kept is left to the implementation: the spec does not say.
        numbers.Should().Contain([2, 3, 5], "rows whose PreviousStatus is a different member are kept");
        numbers.Should().NotContain(4, "the row whose PreviousStatus is Closed is excluded");
    }

    [Fact]
    public void ApplyFilters_NullableEnumerationInOverSeveralNames_ReturnsRowsMatchingAnyOfThem() =>
        Numbers("PreviousStatus", "IN", "Open,inprogress").Should().Equal([2, 3, 5], "IN on a nullable column matches the listed members only");

    // -- Nested path whose leaf is an enumeration --
    [Fact]
    public void ApplyFilters_NestedPathWhoseLeafIsAnEnumeration_FiltersOnTheLeaf() =>
        Numbers("QueueDefaultStatus", "EQUALS", "OPEN", QueueMap).Should().Equal([1, 3], "the map routes the key to Queue.DefaultStatus");

    // -- An unknown name is a validation error, not a silent no-match --
    [Theory]
    [InlineData("Status", "EQUALS", "Archived")]
    [InlineData("Status", "NOT EQUALS", "Archived")]
    [InlineData("Status", "IN", "Open,Archived")]
    [InlineData("PreviousStatus", "EQUALS", "Archived")]
    public void ValidateFilters_UnknownMemberName_IsAValueValidationError(string property, string op, string value)
    {
        Result result = QueryFilterService.ValidateFilters<Ticket>(One(property, op, value), EmptyMap, fieldContract: null);

        result.IsFailure.Should().BeTrue("'Archived' is not a member of TicketStatus");
        Error error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be(
            "Filter.Value.Invalid",
            "an unknown member name is a bad filter VALUE on a filterable column, the 400 every other strategy gives an unparseable value");
        error.Type.Should().Be(ErrorType.Validation, "a validation error is what the API answers with a 400");
    }

    [Fact]
    public void ValidateFilters_UnknownMemberNameAtANestedLeaf_IsAValueValidationError()
    {
        Result result = QueryFilterService.ValidateFilters<Ticket>(One("QueueDefaultStatus", "EQUALS", "Archived"), QueueMap, fieldContract: null);

        result.Errors.Should().ContainSingle()
            .Which.Code.Should().Be("Filter.Value.Invalid", "the nested leaf is an enumeration, and 'Archived' is not one of its members");
    }

    // -- A string-only operator is refused --
    [Fact]
    public void ValidateFilters_StringOnlyOperatorOnAnEnumeration_IsAnOperatorError()
    {
        Result result = QueryFilterService.ValidateFilters<Ticket>(One("Status", "CONTAINS", "Clo"), EmptyMap, fieldContract: null);

        result.Errors.Should().ContainSingle()
            .Which.Code.Should().Be("Filter.Operator.NotSupported", "an enumeration column does not support CONTAINS");
    }

    // -- By name means by name: a numeric string is refused, defined value or not --
    [Theory]
    [InlineData("Status", "EQUALS", "1")]
    [InlineData("Status", "EQUALS", "42")]
    [InlineData("Status", "NOT EQUALS", "1")]
    [InlineData("Status", "NOT EQUALS", "42")]
    [InlineData("Status", "IN", "Open,1")]
    [InlineData("Status", "IN", "42,Closed")]
    [InlineData("PreviousStatus", "EQUALS", "1")]
    [InlineData("PreviousStatus", "EQUALS", "42")]
    [InlineData("PreviousStatus", "NOT EQUALS", "2")]
    [InlineData("PreviousStatus", "NOT EQUALS", "42")]
    [InlineData("PreviousStatus", "IN", "Closed,0")]
    [InlineData("PreviousStatus", "IN", "Open,42")]
    public void ValidateFilters_NumericString_IsAValueValidationError(string property, string op, string value)
    {
        Result result = QueryFilterService.ValidateFilters<Ticket>(One(property, op, value), EmptyMap, fieldContract: null);

        result.IsFailure.Should().BeTrue($"'{value}' carries a number, and an enumeration filters by member name only");
        result.Errors.Should().ContainSingle()
            .Which.Code.Should().Be("Filter.Value.Invalid", "a numeric string is refused like an unknown name, whether or not the number is a defined value");
    }

    // -- IS EMPTY / IS NOT EMPTY: as on the numeric strategies --
    [Theory]
    [InlineData("IS EMPTY", new[] { 1 })]
    [InlineData("is empty", new[] { 1 })]
    [InlineData("IS NOT EMPTY", new[] { 2, 3, 4, 5 })]
    [InlineData("is not empty", new[] { 2, 3, 4, 5 })]
    public void PresenceCheck_OnANullableEnumeration_SelectsByNull(string op, int[] expected)
    {
        Result result = QueryFilterService.ValidateFilters<Ticket>(One("PreviousStatus", op, string.Empty), EmptyMap, fieldContract: null);

        result.Errors.Should().BeEmpty($"'{op}' is accepted on a nullable numeric column, and so on a nullable enumeration");
        Numbers("PreviousStatus", op, string.Empty).Should().Equal(expected, "only row 1 has no PreviousStatus");
    }

    [Theory]
    [InlineData("IS EMPTY")]
    [InlineData("IS NOT EMPTY")]
    public void PresenceCheck_OnANonNullableEnumeration_BehavesAsOnANonNullableNumber(string op)
    {
        // The reference is the int column of the same rows, through the numeric strategy as it is today.
        Result numeric = QueryFilterService.ValidateFilters<Ticket>(One("Number", op, string.Empty), EmptyMap, fieldContract: null);
        Result enumeration = QueryFilterService.ValidateFilters<Ticket>(One("Status", op, string.Empty), EmptyMap, fieldContract: null);

        List<int> numericRows = Numbers("Number", op, string.Empty);
        Numbers("Status", op, string.Empty).Should().Equal(
            numericRows,
            $"'{op}' on a non-nullable enumeration selects what it selects on a non-nullable int: [{string.Join(", ", numericRows)}]");

        enumeration.IsSuccess.Should().Be(
            numeric.IsSuccess,
            $"'{op}' on a non-nullable enumeration validates exactly as on a non-nullable int (numeric: {numeric.IsSuccess})");
        enumeration.Errors.Select(e => e.Code).Should().Equal(numeric.Errors.Select(e => e.Code));
    }

    // -- IS / IS NOT: the grid's spelling of EQUALS / NOT EQUALS --
    [Theory]
    [InlineData("Status", "is", "Closed")]
    [InlineData("Status", "IS", "closed")]
    [InlineData("Status", "is not", "Open")]
    [InlineData("Status", "IS NOT", "OPEN")]
    [InlineData("PreviousStatus", "is", "InProgress")]
    [InlineData("PreviousStatus", "is not", "closed")]
    public void ValidateFilters_IsAndIsNot_AreAccepted(string property, string op, string value)
    {
        Result result = QueryFilterService.ValidateFilters<Ticket>(One(property, op, value), EmptyMap, fieldContract: null);

        result.Errors.Should().BeEmpty($"a grid's enumeration column sends '{op}', a synonym of EQUALS or NOT EQUALS");
    }

    [Theory]
    [InlineData("is", "closed", "EQUALS")]
    [InlineData("IS", "Open", "EQUALS")]
    [InlineData("is not", "open", "NOT EQUALS")]
    [InlineData("IS NOT", "Closed", "NOT EQUALS")]
    public void ApplyFilters_IsAndIsNot_MatchTheirWordForms(string op, string value, string wordForm)
    {
        List<int> bySynonym = Numbers("Status", op, value);
        List<int> byWord = Numbers("Status", wordForm, value);

        bySynonym.Should().Equal(byWord, $"'{op}' means exactly what {wordForm} means");
        bySynonym.Count.Should().BeInRange(1, 4, $"'{op}' '{value}' must narrow the five rows, not be ignored");
    }

    [Fact]
    public void ApplyFilters_IsOnANullableEnumeration_ReturnsOnlyThatMember() =>
        Numbers("PreviousStatus", "is", "inprogress").Should().Equal([3, 5], "rows 3 and 5 have PreviousStatus InProgress");

    [Fact]
    public void ApplyFilters_IsNot_ExcludesThatMember() =>
        Numbers("Status", "is not", "Closed").Should().Equal([1, 2, 5], "every row whose Status is not Closed");
}
