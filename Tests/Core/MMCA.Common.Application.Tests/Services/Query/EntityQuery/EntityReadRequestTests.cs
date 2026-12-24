using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Domain.Entities;

namespace MMCA.Common.Application.Tests.Services.Query.EntityQuery;

/// <summary>
/// What a request means when a caller leaves a member out. A changed default changes every generic read
/// that does not name it, in every application, so the defaults are pinned here.
/// </summary>
public sealed class EntityReadRequestTests
{
    [Fact]
    public void AnEmptyListRequest_AsksForEveryRow_WithoutIncludesOrShaping()
    {
        var request = new EntityListRequest<Row, int>();

        request.Specification.Should().BeNull();
        request.Filters.Should().BeNull();
        request.SortColumn.Should().BeNull();
        request.SortDirection.Should().BeNull();
        request.Fields.Should().BeNull();
        request.PageNumber.Should().BeNull();
        request.PageSize.Should().BeNull();
        request.IncludeFKs.Should().BeFalse();
        request.IncludeChildren.Should().BeFalse();
    }

    [Fact]
    public void AByIdRequest_NeedsOnlyTheId()
    {
        var request = new EntityByIdRequest<Row, int> { Id = 7 };

        request.Id.Should().Be(7);
        request.Specification.Should().BeNull();
        request.Fields.Should().BeNull();
        request.IncludeFKs.Should().BeFalse();
        request.IncludeChildren.Should().BeFalse();
    }

    private sealed class Row : AuditableBaseEntity<int>;
}
