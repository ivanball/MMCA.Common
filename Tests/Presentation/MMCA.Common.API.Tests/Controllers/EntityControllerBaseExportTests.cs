using System.Dynamic;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Settings;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using Moq;
using Moq.Language;

namespace MMCA.Common.API.Tests.Controllers;

public sealed class EntityControllerBaseExportTests : IDisposable
{
    private static readonly DateTimeOffset ExportInstant = new(2026, 8, 13, 10, 15, 0, TimeSpan.Zero);

    private readonly Mock<IEntityQueryService<ExportTestEntity, ExportTestDTO, int>> _queryServiceMock = new();
    private readonly Mock<ILogger<EntityControllerBase<ExportTestEntity, ExportTestDTO, int>>> _loggerMock = new();
    private readonly MemoryStream _body = new();

    private ExportTestController CreateController(int maxPageSize = 500, int maxExportRows = 100_000) =>
        new(_queryServiceMock.Object, _loggerMock.Object)
        {
            ControllerContext = CreateControllerContext(maxPageSize, maxExportRows)
        };

    /// <summary>
    /// Builds the request context the export reads its settings, clock and response body from.
    /// Shared with the scoped-controller tests, which differ only in the controller they construct.
    /// </summary>
    private ControllerContext CreateControllerContext(int maxPageSize, int maxExportRows)
    {
        var settings = Options.Create(new ApplicationSettings { MaxPageSize = maxPageSize, MaxExportRows = maxExportRows });

        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(ExportInstant));
        ServiceProvider serviceProvider = services.BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = serviceProvider
        };
        httpContext.Response.Body = _body;

        return new ControllerContext
        {
            HttpContext = httpContext
        };
    }

    public void Dispose() => _body.Dispose();

    private string BodyText() => Encoding.UTF8.GetString(_body.ToArray());

    private static string[] BodyLines(string body) =>
        body.TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    private static PagedCollectionResult<object> Page(IReadOnlyCollection<object> items, int totalItemCount) =>
        new(items, new PaginationMetadata(totalItemCount, pageSize: items.Count == 0 ? 1 : items.Count, currentPage: 1));

    private static ExportTestDTO Dto(int id, string? name = null, bool isActive = true) =>
        new() { Id = id, Name = name ?? string.Create(CultureInfo.InvariantCulture, $"Name {id}"), IsActive = isActive, CreatedOn = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

    private static ExpandoObject Shaped(params (string Key, object? Value)[] pairs)
    {
        IDictionary<string, object?> expando = new ExpandoObject();
        foreach ((string key, object? value) in pairs)
        {
            expando[key] = value;
        }

        return (ExpandoObject)expando;
    }

    private ISetupSequentialResult<Task<Result<PagedCollectionResult<object>>>> SetupPages() =>
        _queryServiceMock.SetupSequence(q => q.GetAllAsync(
            It.IsAny<bool>(),
            It.IsAny<bool>(),
            It.IsAny<Specification<ExportTestEntity, int>?>(),
            It.IsAny<Dictionary<string, (string, string)>?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<int?>(),
            It.IsAny<int?>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>()));

    // ── Kestrel's default: synchronous I/O on the response body is disallowed ──
    [Fact]
    public async Task ExportAsync_LargerThanOneKilobyte_WhenTheBodyForbidsSynchronousIo_Answers200WithTheWholeCsv()
    {
        var longName = new string('n', 200);
        SetupPages()
            .ReturnsAsync(Result.Success(Page([.. Enumerable.Range(1, 50).Select(i => (object)Dto(i, longName))], totalItemCount: 100)))
            .ReturnsAsync(Result.Success(Page([.. Enumerable.Range(51, 50).Select(i => (object)Dto(i, longName))], totalItemCount: 100)))
            .ReturnsAsync(Result.Success(Page([], totalItemCount: 100)));
        await using var asyncOnlyBody = new MMCA.Common.API.Tests.Export.AsyncOnlyResponseStream();
        ExportTestController sut = CreateController(maxPageSize: 50);
        sut.ControllerContext.HttpContext.Response.Body = asyncOnlyBody;

        IActionResult result = await sut.ExportAsync(cancellationToken: CancellationToken.None);

        result.Should().BeOfType<EmptyResult>();
        sut.ControllerContext.HttpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        string text = Encoding.UTF8.GetString(asyncOnlyBody.ToArray());
        text.Length.Should().BeGreaterThan(20_000);
        string[] lines = BodyLines(text);
        lines.Should().HaveCount(101, because: "the header plus all 100 rows across both pages");
        lines[^1].Should().StartWith("100," + longName);
    }

    // ── Page-loop fan-in ──
    [Fact]
    public async Task ExportAsync_ThreePages_FansInEveryRow()
    {
        SetupPages()
            .ReturnsAsync(Result.Success(Page([Dto(1), Dto(2)], totalItemCount: 5)))
            .ReturnsAsync(Result.Success(Page([Dto(3), Dto(4)], totalItemCount: 5)))
            .ReturnsAsync(Result.Success(Page([Dto(5)], totalItemCount: 5)));
        ExportTestController sut = CreateController(maxPageSize: 2);

        IActionResult result = await sut.ExportAsync(cancellationToken: CancellationToken.None);

        result.Should().BeOfType<EmptyResult>(because: "the CSV was written straight to the response body");
        string[] lines = BodyLines(BodyText());
        lines.Should().HaveCount(6, because: "one header row plus five data rows across three pages");
        lines[1].Should().StartWith("1,Name 1");
        lines[5].Should().StartWith("5,Name 5");
    }

    [Fact]
    public async Task ExportAsync_ShortFirstPage_StopsAfterOneQuery()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1)], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 10);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        _queryServiceMock.Verify(
            q => q.GetAllAsync(
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<Specification<ExportTestEntity, int>?>(),
                It.IsAny<Dictionary<string, (string, string)>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Once,
            "a page shorter than the page size is the last page");
    }

    [Fact]
    public async Task ExportAsync_PagesThroughIncrementingPageNumbers()
    {
        SetupPages()
            .ReturnsAsync(Result.Success(Page([Dto(1)], totalItemCount: 2)))
            .ReturnsAsync(Result.Success(Page([Dto(2)], totalItemCount: 2)))
            .ReturnsAsync(Result.Success(Page([], totalItemCount: 2)));
        ExportTestController sut = CreateController(maxPageSize: 1);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        foreach (int pageNumber in new[] { 1, 2, 3 })
        {
            _queryServiceMock.Verify(
                q => q.GetAllAsync(
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<Specification<ExportTestEntity, int>?>(),
                    It.IsAny<Dictionary<string, (string, string)>?>(),
                    It.IsAny<string?>(),
                    It.IsAny<string?>(),
                    It.IsAny<string?>(),
                    pageNumber,
                    1,
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    // ── Truncation ──
    [Fact]
    public async Task ExportAsync_AlwaysAdvertisesTheRowLimit()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1)], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 10, maxExportRows: 7);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        sut.Response.Headers[EntityControllerBase<ExportTestEntity, ExportTestDTO, int>.ExportRowLimitHeaderName]
            .ToString().Should().Be("7", because: "the ceiling is knowable before the body starts, so it rides in a header");
    }

    [Fact]
    public async Task ExportAsync_CapReachedMidPage_AppendsTruncationMarker()
    {
        SetupPages()
            .ReturnsAsync(Result.Success(Page([Dto(1), Dto(2)], totalItemCount: 10)))
            .ReturnsAsync(Result.Success(Page([Dto(3), Dto(4)], totalItemCount: 10)));
        ExportTestController sut = CreateController(maxPageSize: 2, maxExportRows: 3);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        string[] lines = BodyLines(BodyText());
        lines.Should().HaveCount(5, because: "header plus three data rows plus the truncation marker");
        lines[^1].Should().Be("# export truncated at 3 rows");
        sut.Response.Headers[EntityControllerBase<ExportTestEntity, ExportTestDTO, int>.ExportRowLimitHeaderName]
            .ToString().Should().Be("3");
    }

    [Fact]
    public async Task ExportAsync_CapOnPageBoundaryWithMoreRows_AppendsTruncationMarker()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1), Dto(2)], totalItemCount: 9)));
        ExportTestController sut = CreateController(maxPageSize: 2, maxExportRows: 2);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        BodyLines(BodyText())[^1].Should().Be(
            "# export truncated at 2 rows",
            because: "the total says rows were left behind even though the cap fell on a page boundary");
    }

    [Fact]
    public async Task ExportAsync_CapOnPageBoundaryWithNoMoreRows_WritesNoMarker()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1), Dto(2)], totalItemCount: 2)));
        ExportTestController sut = CreateController(maxPageSize: 2, maxExportRows: 2);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        string body = BodyText();
        body.Should().NotContain("# export truncated", because: "the export is complete, it just happens to end at the cap");
        BodyLines(body).Should().HaveCount(3);
    }

    [Fact]
    public async Task ExportAsync_WithinTheCap_WritesNoMarker()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1)], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 10, maxExportRows: 100);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        BodyText().Should().NotContain("# export truncated");
    }

    // ── Column resolution ──
    [Fact]
    public async Task ExportAsync_NoFields_UsesCamelCaseDtoColumns()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1, "Ada")], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 10);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        string[] lines = BodyLines(BodyText());
        lines[0].Should().Be("id,name,isActive,createdOn", because: "CSV columns must match the JSON property names");
        lines[1].Should().Be("1,Ada,true,2026-01-01T00:00:00.0000000Z");
    }

    [Fact]
    public async Task ExportAsync_WithFields_UsesShapedRowKeys()
    {
        SetupPages().ReturnsAsync(Result.Success(Page(
            [Shaped(("id", 1), ("name", "Ada")), Shaped(("id", 2), ("name", "Grace"))],
            totalItemCount: 2)));
        ExportTestController sut = CreateController(maxPageSize: 10);

        await sut.ExportAsync(fields: "Id,Name", cancellationToken: CancellationToken.None);

        string[] lines = BodyLines(BodyText());
        lines[0].Should().Be("id,name", because: "the query service already shaped the rows to the requested fields");
        lines[1].Should().Be("1,Ada");
        lines[2].Should().Be("2,Grace");
    }

    [Fact]
    public async Task ExportAsync_EmptyResult_WritesHeaderOnly()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([], totalItemCount: 0)));
        ExportTestController sut = CreateController(maxPageSize: 10);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        string[] lines = BodyLines(BodyText());
        lines.Should().ContainSingle(because: "an empty export still names its columns");
        lines[0].Should().Be("id,name,isActive,createdOn");
    }

    [Fact]
    public async Task ExportAsync_EmptyResultWithFields_HeaderIsTheRequestedSubset()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([], totalItemCount: 0)));
        ExportTestController sut = CreateController(maxPageSize: 10);

        await sut.ExportAsync(fields: "Name,Id", cancellationToken: CancellationToken.None);

        BodyLines(BodyText())[0].Should().Be(
            "id,name",
            because: "with no row to read keys from, the columns come from the DTO filtered to the requested fields, in DTO order");
    }

    // ── Escaping through the endpoint ──
    [Fact]
    public async Task ExportAsync_ValuesNeedingEscape_AreQuoted()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1, "Doe, Jane")], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 10);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        BodyText().Should().Contain("1,\"Doe, Jane\",true,");
    }

    [Fact]
    public async Task ExportAsync_WritesExactlyOneByteOrderMark()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1)], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 10);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        byte[] bytes = _body.ToArray();
        Convert.ToHexString(bytes.Take(3).ToArray()).Should().Be("EFBBBF");
        BodyText().Count(c => c == '\uFEFF').Should().Be(1);
    }

    // ── Response metadata ──
    [Fact]
    public async Task ExportAsync_SetsCsvContentTypeAndAttachmentFileName()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1)], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 10);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        sut.Response.ContentType.Should().Be("text/csv; charset=utf-8");
        sut.Response.Headers.ContentDisposition.ToString().Should().Be(
            "attachment; filename=\"ExportTest-20260813T101500Z.csv\"",
            because: "the file name is the controller stem plus an invariant UTC timestamp from the time provider");
    }

    // ── Failures ──
    [Fact]
    public async Task ExportAsync_FirstPageFailure_ReturnsProblemDetailsAndWritesNothing()
    {
        SetupPages().ReturnsAsync(Result.Failure<PagedCollectionResult<object>>(
            Error.NotFoundError("Test.NotFound", "Not found")));
        ExportTestController sut = CreateController(maxPageSize: 10);

        IActionResult result = await sut.ExportAsync(cancellationToken: CancellationToken.None);

        var objectResult = result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
        _body.ToArray().Should().BeEmpty(because: "nothing was flushed, so the status line was still ours to set");
    }

    [Fact]
    public async Task ExportAsync_LaterPageFailure_AppendsIncompleteMarker()
    {
        SetupPages()
            .ReturnsAsync(Result.Success(Page([Dto(1), Dto(2)], totalItemCount: 10)))
            .ReturnsAsync(Result.Failure<PagedCollectionResult<object>>(
                Error.Validation("Test.Failure", "Query blew up")));
        ExportTestController sut = CreateController(maxPageSize: 2);

        IActionResult result = await sut.ExportAsync(cancellationToken: CancellationToken.None);

        result.Should().BeOfType<EmptyResult>(because: "the headers were already sent, so Problem Details is no longer reachable");
        BodyLines(BodyText())[^1].Should().Be("# export incomplete after 2 rows");
    }

    [Fact]
    public async Task ExportAsync_LaterPageFailureWithLineBreaks_LogsTheStopAsOneLineWithCodeAndMessage()
    {
        SetupPages()
            .ReturnsAsync(Result.Success(Page([Dto(1), Dto(2)], totalItemCount: 10)))
            .ReturnsAsync(Result.Failure<PagedCollectionResult<object>>(
                Error.Validation("Test.\r\nFailure", "Query blew up\r\nFORGED LINE\nsecond\rthird")));
        var logger = new LineRecordingLogger();
        var sut = new ExportTestController(_queryServiceMock.Object, logger)
        {
            ControllerContext = CreateControllerContext(maxPageSize: 2, maxExportRows: 100_000)
        };

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        string stopLine = logger.Warnings.Should().ContainSingle(line => line.Contains("stopped after", StringComparison.Ordinal)).Subject;
        stopLine.Should().NotContain("\r").And.NotContain("\n");
        stopLine.Should().Contain("Test.Failure", "the error code is written, with its line break removed");
        stopLine.Should().Contain("Query blew up").And.Contain("FORGED LINE").And.Contain("second").And.Contain("third");
    }

    /// <summary>Records the formatted text of every Warning the controller logs.</summary>
    private sealed class LineRecordingLogger : ILogger<EntityControllerBase<ExportTestEntity, ExportTestDTO, int>>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    // ── Query surface pass-through ──
    [Fact]
    public async Task ExportAsync_PassesFiltersSortAndIncludesToTheQueryService()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1)], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 25);
        var filters = new Dictionary<string, (string Operator, string Value)>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = ("contains", "ada")
        };

        await sut.ExportAsync(
            includeFKs: true,
            sortColumn: "Name",
            sortDirection: "desc",
            fields: null,
            filters: filters,
            cancellationToken: CancellationToken.None);

        _queryServiceMock.Verify(
            q => q.GetAllAsync(
                true,
                false,
                null,
                filters,
                "Name",
                "desc",
                null,
                1,
                25,
                false,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "the export must query exactly what the paged endpoint would, at the max page size");
    }

    [Fact]
    public async Task ExportAsync_DefaultSwitches_RequestWithoutIncludeFKs_AsksForNoChildrenAndNoFKs()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1)], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 25);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        _queryServiceMock.Verify(
            q => q.GetAllAsync(
                false,
                false,
                It.IsAny<Specification<ExportTestEntity, int>?>(),
                It.IsAny<Dictionary<string, (string, string)>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Once,
            "with both switches at their default the export loads neither children nor foreign keys unless the request asks");
        _queryServiceMock.Verify(
            q => q.GetAllAsync(
                It.IsAny<bool>(),
                true,
                It.IsAny<Specification<ExportTestEntity, int>?>(),
                It.IsAny<Dictionary<string, (string, string)>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // -- Caller gate (AuthorizeExport) --
    [Fact]
    public async Task ExportAsync_CallerGateRefuses_Answers403ProblemDetailsAndQueriesNothing()
    {
        var sut = new GatedExportTestController(_queryServiceMock.Object, _loggerMock.Object, allowCaller: false)
        {
            ControllerContext = CreateControllerContext(maxPageSize: 10, maxExportRows: 100)
        };

        IActionResult result = await sut.ExportAsync(cancellationToken: CancellationToken.None);

        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        System.Text.Json.JsonSerializer.Serialize(problem.Extensions["errors"])
            .Should().Contain(EntityControllerBase<ExportTestEntity, ExportTestDTO, int>.ExportNotPermittedErrorCode);
        _body.ToArray().Should().BeEmpty(because: "a refused caller gets no header row and no data");
        _queryServiceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExportAsync_CallerGateAdmits_ExportsAsUsual()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1, "Ada")], totalItemCount: 1)));
        var sut = new GatedExportTestController(_queryServiceMock.Object, _loggerMock.Object, allowCaller: true)
        {
            ControllerContext = CreateControllerContext(maxPageSize: 10, maxExportRows: 100)
        };

        IActionResult result = await sut.ExportAsync(cancellationToken: CancellationToken.None);

        result.Should().BeOfType<EmptyResult>();
        BodyLines(BodyText()).Should().HaveCount(2, because: "an admitted caller gets the header row and the one data row");
    }

    [Fact]
    public async Task ExportAsync_CallerGateReturnsItsOwnError_ThatErrorIsAnswered()
    {
        var ownError = Error.Forbidden("Owner.Unresolvable", "Access denied.");
        var sut = new CustomErrorGatedExportTestController(_queryServiceMock.Object, _loggerMock.Object, ownError)
        {
            ControllerContext = CreateControllerContext(maxPageSize: 10, maxExportRows: 100)
        };

        IActionResult result = await sut.ExportAsync(cancellationToken: CancellationToken.None);

        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        string errors = System.Text.Json.JsonSerializer.Serialize(problem.Extensions["errors"]);
        errors.Should().Contain("Owner.Unresolvable", because: "an existing gate's own code survives the hook");
        errors.Should().NotContain(EntityControllerBase<ExportTestEntity, ExportTestDTO, int>.ExportNotPermittedErrorCode);
        _queryServiceMock.VerifyNoOtherCalls();
    }

    // ── Scoping hook (fail-closed) ──
    [Fact]
    public async Task ExportAsync_NoScopeAndNoOptIn_IsRefusedAndQueriesNothing()
    {
        var sut = new DefaultExportTestController(_queryServiceMock.Object, _loggerMock.Object)
        {
            ControllerContext = CreateControllerContext(maxPageSize: 10, maxExportRows: 100)
        };

        IActionResult result = await sut.ExportAsync(cancellationToken: CancellationToken.None);

        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
        _body.ToArray().Should().BeEmpty(because: "a refused export writes no header row and no data");
        _queryServiceMock.Verify(
            q => q.GetAllAsync(
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<Specification<ExportTestEntity, int>?>(),
                It.IsAny<Dictionary<string, (string, string)>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "fail-closed means the unscoped query is never issued, not issued and discarded");
    }

    [Fact]
    public async Task ExportAsync_ExplicitlyUnscoped_QueriesUnscopedAndWritesEveryRow()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1, "Ada"), Dto(2, "Grace")], totalItemCount: 2)));
        ExportTestController sut = CreateController(maxPageSize: 10);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        BodyText().Should().Be(
            "﻿id,name,isActive,createdOn\r\n"
            + "1,Ada,true,2026-01-01T00:00:00.0000000Z\r\n"
            + "2,Grace,true,2026-01-01T00:00:00.0000000Z\r\n",
            because: "a controller that opts in through AllowUnscopedExport exports the whole table");
        _queryServiceMock.Verify(
            q => q.GetAllAsync(
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                null,
                It.IsAny<Dictionary<string, (string, string)>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Once,
            "with the opt-in, a null specification is the deliberate whole-table query");
    }

    [Fact]
    public async Task ExportAsync_OverriddenSpecification_FiltersEveryPage()
    {
        var queryService = new SpecificationHonoringQueryService(Enumerable.Range(1, 7));
        var specification = new InlineSpecification<ExportTestEntity, int>(e => e.Id % 2 == 1);
        var sut = new ScopedExportTestController(queryService, _loggerMock.Object, specification)
        {
            ControllerContext = CreateControllerContext(maxPageSize: 2, maxExportRows: 100)
        };

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        queryService.SpecificationsSeen.Should().HaveCount(3, because: "four matching rows at two per page take three queries");
        queryService.SpecificationsSeen.Should().AllSatisfy(
            seen => seen.Should().BeSameAs(specification),
            because: "a specification applied only to the first page would leak the rest of the table");
        string[] lines = BodyLines(BodyText());
        lines.Should().HaveCount(5, because: "header plus the four odd-numbered rows");
        lines[1..].Select(line => line.Split(',')[0]).Should().Equal("1", "3", "5", "7");
    }

    [Fact]
    public async Task ExportAsync_OverriddenSpecification_TruncationCountsTheFilteredSet()
    {
        var queryService = new SpecificationHonoringQueryService(Enumerable.Range(1, 7));
        var specification = new InlineSpecification<ExportTestEntity, int>(e => e.Id % 2 == 1);
        var sut = new ScopedExportTestController(queryService, _loggerMock.Object, specification)
        {
            ControllerContext = CreateControllerContext(maxPageSize: 2, maxExportRows: 3)
        };

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        string[] lines = BodyLines(BodyText());
        lines.Should().HaveCount(5, because: "header plus three data rows plus the truncation marker");
        lines[1..4].Should().Equal("1,Name 1,true,2026-01-01T00:00:00.0000000Z", "3,Name 3,true,2026-01-01T00:00:00.0000000Z", "5,Name 5,true,2026-01-01T00:00:00.0000000Z");
        lines[^1].Should().Be(
            "# export truncated at 3 rows",
            because: "the ceiling counts the rows the specification allowed, not the rows the table holds");
    }

    // ── Settings resolution ──
    [Fact]
    public async Task ExportAsync_NonPositiveConfiguredCap_FallsBackToTheDefault()
    {
        SetupPages().ReturnsAsync(Result.Success(Page([Dto(1)], totalItemCount: 1)));
        ExportTestController sut = CreateController(maxPageSize: 10, maxExportRows: 0);

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        sut.Response.Headers[EntityControllerBase<ExportTestEntity, ExportTestDTO, int>.ExportRowLimitHeaderName]
            .ToString().Should().Be("100000", because: "a cap of zero would serve every caller a header-only file");
        BodyLines(BodyText()).Should().HaveCount(2);
    }
}

/// <summary>
/// A controller that deliberately opts in to whole-table exports, so the format tests exercise the
/// explicit-unscoped path.
/// </summary>
public sealed class ExportTestController(
    IEntityQueryService<ExportTestEntity, ExportTestDTO, int> queryService,
    ILogger<EntityControllerBase<ExportTestEntity, ExportTestDTO, int>> logger)
    : EntityControllerBase<ExportTestEntity, ExportTestDTO, int>(queryService, logger)
{
    protected override bool AllowUnscopedExport => true;
}

/// <summary>A controller that overrides nothing: no row scope and no opt-in, so its export is refused.</summary>
public sealed class DefaultExportTestController(
    IEntityQueryService<ExportTestEntity, ExportTestDTO, int> queryService,
    ILogger<EntityControllerBase<ExportTestEntity, ExportTestDTO, int>> logger)
    : EntityControllerBase<ExportTestEntity, ExportTestDTO, int>(queryService, logger);

/// <summary>
/// A whole-table exporter whose download is limited to a caller audience through the
/// <c>AuthorizeExport</c> hook, standing in for the consumer controllers that gate the export on a
/// privileged reader.
/// </summary>
public sealed class GatedExportTestController(
    IEntityQueryService<ExportTestEntity, ExportTestDTO, int> queryService,
    ILogger<EntityControllerBase<ExportTestEntity, ExportTestDTO, int>> logger,
    bool allowCaller)
    : EntityControllerBase<ExportTestEntity, ExportTestDTO, int>(queryService, logger)
{
    protected override bool AllowUnscopedExport => true;

    protected override Result AuthorizeExport() => allowCaller ? Result.Success() : ExportNotPermitted();
}

/// <summary>A gated exporter that forwards an existing gate's own failure (an ownership check, say).</summary>
public sealed class CustomErrorGatedExportTestController(
    IEntityQueryService<ExportTestEntity, ExportTestDTO, int> queryService,
    ILogger<EntityControllerBase<ExportTestEntity, ExportTestDTO, int>> logger,
    Error gateError)
    : EntityControllerBase<ExportTestEntity, ExportTestDTO, int>(queryService, logger)
{
    protected override bool AllowUnscopedExport => true;

    protected override Result AuthorizeExport() => Result.Failure(gateError);
}

/// <summary>
/// A controller that row-scopes its export, standing in for the consumer controllers whose list
/// endpoints already filter by ownership.
/// </summary>
public sealed class ScopedExportTestController(
    IEntityQueryService<ExportTestEntity, ExportTestDTO, int> queryService,
    ILogger<EntityControllerBase<ExportTestEntity, ExportTestDTO, int>> logger,
    Specification<ExportTestEntity, int>? specification)
    : EntityControllerBase<ExportTestEntity, ExportTestDTO, int>(queryService, logger)
{
    protected override Specification<ExportTestEntity, int>? GetExportSpecification() => specification;
}

/// <summary>
/// Query-service stand-in that actually honors the specification it is handed and records every
/// one it sees, so a test can prove the export scoped EVERY page rather than only the first query.
/// A Moq sequence cannot show that: it replays the same rows whatever it is asked.
/// </summary>
public sealed class SpecificationHonoringQueryService(IEnumerable<int> ids)
    : IEntityQueryService<ExportTestEntity, ExportTestDTO, int>
{
    private readonly List<ExportTestEntity> _rows = [.. ids.Select(id => new ExportTestEntity { Id = id })];

    /// <summary>Gets the specification passed to each page query, in call order.</summary>
    public List<ISpecification<ExportTestEntity, int>?> SpecificationsSeen { get; } = [];

    public IEntityDTOMapper<ExportTestEntity, ExportTestDTO, int> DTOMapper => throw new NotSupportedException();

    public Task<Result<PagedCollectionResult<object>>> GetAllAsync(
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<ExportTestEntity, int>? specification = null,
        Dictionary<string, (string Operator, string Value)>? filters = null,
        string? sortColumn = null,
        string? sortDirection = null,
        string? fields = null,
        int? pageNumber = null,
        int? pageSize = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
    {
        SpecificationsSeen.Add(specification);

        List<ExportTestEntity> matching = [.. _rows.Where(row => specification is null || specification.IsSatisfiedBy(row))];
        int size = Math.Max(1, pageSize ?? matching.Count);
        int page = Math.Max(1, pageNumber ?? 1);

        IReadOnlyCollection<object> items =
        [
            .. matching
                .Skip((page - 1) * size)
                .Take(size)
                .Select(row => (object)new ExportTestDTO
                {
                    Id = row.Id,
                    Name = string.Create(CultureInfo.InvariantCulture, $"Name {row.Id}"),
                    IsActive = true,
                    CreatedOn = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                })
        ];

        return Task.FromResult(Result.Success(
            new PagedCollectionResult<object>(items, new PaginationMetadata(matching.Count, size, page))));
    }

    public Task<Result<PagedCollectionResult<object>>> GetAllAsync(
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<ExportTestEntity, int>? specification = null,
        string? fields = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<Result<IReadOnlyCollection<BaseLookup<int>>>> GetAllForLookupAsync(
        string nameProperty,
        Expression<Func<ExportTestEntity, bool>>? where = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<Result<ExportTestEntity>> GetEntityByIdAsync(
        string idValue,
        string? idField = null,
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<ExportTestEntity, int>? specification = null,
        string? fields = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<Result<object>> GetByIdAsync(
        int id,
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<ExportTestEntity, int>? specification = null,
        string? fields = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<bool> ExistsAsync(
        Expression<Func<ExportTestEntity, bool>> where,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<Result<KeysetCollectionResult<ExportTestDTO>>> GetPageByCursorAsync(
        KeysetPageRequest request,
        ISpecification<ExportTestEntity, int>? specification = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<Result<KeysetCollectionResult<EntityChange<ExportTestDTO, int>>>> GetChangesSinceAsync(
        DateTime? since,
        string? cursor,
        int pageSize,
        ISpecification<ExportTestEntity, int>? specification = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

public sealed class ExportShapeTestController(
    IEntityQueryService<ExportTestEntity, ExportShapeTestDTO, int> queryService,
    ILogger<EntityControllerBase<ExportTestEntity, ExportShapeTestDTO, int>> logger)
    : EntityControllerBase<ExportTestEntity, ExportShapeTestDTO, int>(queryService, logger)
{
    protected override bool AllowUnscopedExport => true;
}

public sealed class ExportTestEntity : AuditableBaseEntity<int>;

public sealed record ExportTestDTO : IBaseDTO<int>
{
    public required int Id { get; init; }

    public string? Name { get; init; }

    public bool IsActive { get; init; }

    public DateTime CreatedOn { get; init; }
}

/// <summary>
/// A DTO carrying one of each shape the CSV formatter has to decide about: scalars, a binary
/// concurrency token, a binary memory, a child collection, and a value object.
/// </summary>
public sealed record ExportShapeTestDTO : IBaseDTO<int>
{
    public required int Id { get; init; }

    public string? Name { get; init; }

    public byte[] RowVersion { get; init; } = [];

    public ReadOnlyMemory<byte> Signature { get; init; }

    public IReadOnlyCollection<string> Comments { get; init; } = [];

    public ExportMoney? Price { get; init; }
}

/// <summary>A value object with a meaningful invariant string form, which the export must keep.</summary>
public sealed record ExportMoney(decimal Amount, string Currency)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Amount} {Currency}");
}

/// <summary>
/// Covers the column-selection rules: a property whose value cannot render a faithful scalar cell
/// (a binary token, a child collection) produces no column at all, in either the reflection path or
/// the shaped <c>fields=</c> path, and naming one explicitly is a validation failure rather than a
/// silent omission.
/// </summary>
public sealed class EntityControllerBaseExportColumnTests : IDisposable
{
    private readonly Mock<IEntityQueryService<ExportTestEntity, ExportShapeTestDTO, int>> _queryServiceMock = new();
    private readonly Mock<ILogger<EntityControllerBase<ExportTestEntity, ExportShapeTestDTO, int>>> _loggerMock = new();
    private readonly MemoryStream _body = new();

    public void Dispose() => _body.Dispose();

    private ExportShapeTestController CreateController()
    {
        var settings = Options.Create(new ApplicationSettings { MaxPageSize = 10, MaxExportRows = 100 });

        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2026, 8, 14, 9, 0, 0, TimeSpan.Zero)));
        ServiceProvider serviceProvider = services.BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = serviceProvider
        };
        httpContext.Response.Body = _body;

        return new ExportShapeTestController(_queryServiceMock.Object, _loggerMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };
    }

    private string[] BodyLines() =>
        Encoding.UTF8.GetString(_body.ToArray()).TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    private void SetupPage(IReadOnlyCollection<object> items) =>
        _queryServiceMock.Setup(q => q.GetAllAsync(
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<Specification<ExportTestEntity, int>?>(),
                It.IsAny<Dictionary<string, (string, string)>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new PagedCollectionResult<object>(
                items,
                new PaginationMetadata(items.Count, pageSize: 10, currentPage: 1))));

    [Fact]
    public async Task ExportAsync_BinaryAndCollectionProperties_ProduceNoColumns()
    {
        SetupPage([
            new ExportShapeTestDTO
            {
                Id = 1,
                Name = "Ada",
                RowVersion = [1, 2, 3],
                Signature = new byte[] { 4, 5 },
                Comments = ["first", "second"],
                Price = new ExportMoney(9.5m, "USD")
            }
        ]);
        ExportShapeTestController sut = CreateController();

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        string[] lines = BodyLines();
        lines[0].Should().Be(
            "id,name,price",
            because: "a rowversion renders its type name and a child collection renders the materialized list type, so neither earns a column");
        lines[1].Should().Be(
            "1,Ada,9.5 USD",
            because: "a value object still renders through its invariant ToString, which is the whole point of dropping only the two unrenderable categories");
    }

    [Fact]
    public async Task ExportAsync_EmptyResult_HeaderAlsoDropsThoseColumns()
    {
        SetupPage([]);
        ExportShapeTestController sut = CreateController();

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        BodyLines().Should().ContainSingle().Which.Should().Be(
            "id,name,price",
            because: "the DTO-shape fallback must name the same columns a populated export would");
    }

    [Fact]
    public async Task ExportAsync_ShapedRowCarryingADroppedKey_OmitsThatColumn()
    {
        IDictionary<string, object?> shaped = new ExpandoObject();
        shaped["id"] = 1;
        shaped["rowVersion"] = new byte[] { 1, 2, 3 };
        shaped["price"] = new ExportMoney(3m, "EUR");
        SetupPage([(ExpandoObject)shaped]);
        ExportShapeTestController sut = CreateController();

        await sut.ExportAsync(fields: "Id,Price", cancellationToken: CancellationToken.None);

        string[] lines = BodyLines();
        lines[0].Should().Be("id,price", because: "the shaped path filters the row's own keys too, not just the reflected properties");
        lines[1].Should().Be("1,3 EUR");
    }

    [Fact]
    public async Task ExportAsync_FieldsNamingADroppedProperty_FailsValidation()
    {
        ExportShapeTestController sut = CreateController();

        IActionResult result = await sut.ExportAsync(fields: "Id,rowversion", cancellationToken: CancellationToken.None);

        var objectResult = result as ObjectResult;
        objectResult.Should().NotBeNull();
        objectResult!.StatusCode.Should().Be(
            StatusCodes.Status400BadRequest,
            because: "an unexportable field is a validation failure, exactly as an unknown field is on the JSON endpoints");
        objectResult.Value.Should().BeOfType<ProblemDetails>();
        _body.ToArray().Should().BeEmpty(because: "the request is rejected before the first page is queried");
        _queryServiceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExportAsync_FieldsNamingOnlyExportableProperties_Succeeds()
    {
        SetupPage([]);
        ExportShapeTestController sut = CreateController();

        IActionResult result = await sut.ExportAsync(fields: "Id,Name", cancellationToken: CancellationToken.None);

        result.Should().BeOfType<EmptyResult>(because: "the validation gate only rejects the fields the export cannot render");
        BodyLines()[0].Should().Be("id,name");
    }
}

/// <summary>
/// Pins security review 2026-11-21 item R5: a controller can make its export load the navigations
/// its DTO computes a column from. Overriding <c>ExportIncludeChildren</c> loads child collections, so
/// a count computed from them reaches the CSV while the collection itself still earns no column, and
/// overriding <c>ExportIncludeFKs</c> loads foreign keys even when the request does not ask.
/// </summary>
public sealed class EntityControllerBaseExportNavigationTests : IDisposable
{
    private readonly Mock<IEntityQueryService<ExportTestEntity, ExportNavigationTestDTO, int>> _queryServiceMock = new();
    private readonly Mock<ILogger<EntityControllerBase<ExportTestEntity, ExportNavigationTestDTO, int>>> _loggerMock = new();
    private readonly MemoryStream _body = new();

    public void Dispose() => _body.Dispose();

    [Fact]
    public async Task ExportAsync_ControllerOverridingExportIncludeChildren_LoadsChildrenAndWritesTheComputedCount()
    {
        SetupDataSource();
        var sut = Attach(new ChildrenExportTestController(_queryServiceMock.Object, _loggerMock.Object));

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        VerifyQueried(includeFKs: false, includeChildren: true);
        string[] lines = BodyLines();
        lines[0].Should().Be(
            "id,name,commentCount",
            because: "the computed count is a scalar column and the child collection still produces none");
        lines[1].Should().Be("1,Ada,3", because: "the count is computed from the children the export now loads");
    }

    [Fact]
    public async Task ExportAsync_ControllerOverridingExportIncludeFKs_LoadsForeignKeysWithoutTheRequestAsking()
    {
        SetupDataSource();
        var sut = Attach(new ForeignKeysExportTestController(_queryServiceMock.Object, _loggerMock.Object));

        await sut.ExportAsync(includeFKs: false, cancellationToken: CancellationToken.None);

        VerifyQueried(includeFKs: true, includeChildren: false);
    }

    [Fact]
    public async Task ExportAsync_ControllerWithDefaultSwitches_ComputedCountSeesNoChildren()
    {
        SetupDataSource();
        var sut = Attach(new NavigationDefaultExportTestController(_queryServiceMock.Object, _loggerMock.Object));

        await sut.ExportAsync(cancellationToken: CancellationToken.None);

        VerifyQueried(includeFKs: false, includeChildren: false);
        string[] lines = BodyLines();
        lines[0].Should().Be("id,name,commentCount");
        lines[1].Should().Be("1,Ada,0", because: "without the override the children are not loaded");
    }

    private TController Attach<TController>(TController controller)
        where TController : EntityControllerBase<ExportTestEntity, ExportNavigationTestDTO, int>
    {
        var settings = Options.Create(new ApplicationSettings { MaxPageSize = 10, MaxExportRows = 100 });

        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero)));

        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        httpContext.Response.Body = _body;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        return controller;
    }

    private string[] BodyLines() =>
        Encoding.UTF8.GetString(_body.ToArray()).TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Stands in for the real data source: the DTO's count is computed from the child collection, which
    /// is populated only when the query asks for children.
    /// </summary>
    private void SetupDataSource()
    {
        SetupPage(includeChildren: true, ["first", "second", "third"]);
        SetupPage(includeChildren: false, []);
    }

    private void SetupPage(bool includeChildren, IReadOnlyCollection<string> comments) =>
        _queryServiceMock.Setup(q => q.GetAllAsync(
                It.IsAny<bool>(),
                includeChildren,
                It.IsAny<Specification<ExportTestEntity, int>?>(),
                It.IsAny<Dictionary<string, (string, string)>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new PagedCollectionResult<object>(
                [new ExportNavigationTestDTO { Id = 1, Name = "Ada", Comments = comments, CommentCount = comments.Count }],
                new PaginationMetadata(1, pageSize: 10, currentPage: 1))));

    private void VerifyQueried(bool includeFKs, bool includeChildren) =>
        _queryServiceMock.Verify(
            q => q.GetAllAsync(
                includeFKs,
                includeChildren,
                It.IsAny<Specification<ExportTestEntity, int>?>(),
                It.IsAny<Dictionary<string, (string, string)>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
}

/// <summary>A DTO with a scalar computed from a child collection, and the collection itself.</summary>
public sealed record ExportNavigationTestDTO : IBaseDTO<int>
{
    public required int Id { get; init; }

    public string? Name { get; init; }

    public IReadOnlyCollection<string> Comments { get; init; } = [];

    public int CommentCount { get; init; }
}

public sealed class NavigationDefaultExportTestController(
    IEntityQueryService<ExportTestEntity, ExportNavigationTestDTO, int> queryService,
    ILogger<EntityControllerBase<ExportTestEntity, ExportNavigationTestDTO, int>> logger)
    : EntityControllerBase<ExportTestEntity, ExportNavigationTestDTO, int>(queryService, logger)
{
    protected override bool AllowUnscopedExport => true;
}

public sealed class ChildrenExportTestController(
    IEntityQueryService<ExportTestEntity, ExportNavigationTestDTO, int> queryService,
    ILogger<EntityControllerBase<ExportTestEntity, ExportNavigationTestDTO, int>> logger)
    : EntityControllerBase<ExportTestEntity, ExportNavigationTestDTO, int>(queryService, logger)
{
    protected override bool AllowUnscopedExport => true;

    protected override bool ExportIncludeChildren => true;
}

public sealed class ForeignKeysExportTestController(
    IEntityQueryService<ExportTestEntity, ExportNavigationTestDTO, int> queryService,
    ILogger<EntityControllerBase<ExportTestEntity, ExportNavigationTestDTO, int>> logger)
    : EntityControllerBase<ExportTestEntity, ExportNavigationTestDTO, int>(queryService, logger)
{
    protected override bool AllowUnscopedExport => true;

    protected override bool ExportIncludeFKs => true;
}
