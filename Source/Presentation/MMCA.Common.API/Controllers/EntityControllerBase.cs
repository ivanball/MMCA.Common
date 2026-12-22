using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Asp.Versioning;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Export;
using MMCA.Common.API.ModelBinders;
using MMCA.Common.API.Pagination;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Application.Settings;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;

namespace MMCA.Common.API.Controllers;

/// <summary>
/// Generic read-only controller base providing GET endpoints (all, paged, lookup, by-id, CSV export,
/// and the opt-in cursor and change-feed reads) for any entity.
/// Supports field projection via the <c>fields</c> query parameter, server-side filtering, sorting,
/// and pagination with metadata in the <c>X-Pagination</c> response header.
/// </summary>
/// <typeparam name="TEntity">The domain entity type, must inherit from <see cref="AuditableBaseEntity{TIdentifierType}"/>.</typeparam>
/// <typeparam name="TEntityDTO">The DTO returned to clients, must implement <see cref="IBaseDTO{TIdentifierType}"/>.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type (e.g., <see langword="int"/>, <see cref="Guid"/>).</typeparam>
[ApiController]
[Route("[controller]")]
[ApiVersion("1.0")]
public abstract class EntityControllerBase<
    TEntity,
    TEntityDTO,
    TIdentifierType>(
    IEntityQueryService<TEntity, TEntityDTO, TIdentifierType> queryService,
    ILogger<EntityControllerBase<TEntity, TEntityDTO, TIdentifierType>> logger)
    : ApiControllerBase, IEntityControllerBase<TEntityDTO, TIdentifierType>
    where TEntity : AuditableBaseEntity<TIdentifierType>
    where TEntityDTO : IBaseDTO<TIdentifierType>
    where TIdentifierType : notnull
{
    protected IEntityQueryService<TEntity, TEntityDTO, TIdentifierType> QueryService { get; } = queryService ?? throw new ArgumentNullException(nameof(queryService));

    /// <summary>
    /// Gets the logger instance for derived controllers.
    /// </summary>
    protected ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// Gets the maximum page size from application settings, falling back to 500.
    /// Resolved per-request from DI to support runtime configuration changes. Clamped to the query
    /// pipeline's own ceiling (<see cref="Application.Services.Query.EntityQueryPipeline.MaxUnboundedResultLimit"/>),
    /// which caps every page anyway, so the pagination metadata and the export loop never assume a
    /// page size the pipeline does not serve.
    /// </summary>
    protected int MaxPageSize
    {
        get
        {
            var settings = HttpContext.RequestServices.GetService<IOptions<ApplicationSettings>>()?.Value;
            return Math.Clamp(settings?.MaxPageSize ?? 500, 1, Application.Services.Query.EntityQueryPipeline.MaxUnboundedResultLimit);
        }
    }

    /// <summary>
    /// Gets the maximum number of rows <see cref="ExportAsync"/> streams before it stops and appends
    /// its truncation marker, from application settings, falling back to
    /// <see cref="DefaultMaxExportRows"/>. Resolved per-request from DI exactly like
    /// <see cref="MaxPageSize"/>.
    /// </summary>
    /// <remarks>
    /// A configured value of zero or less is treated as "not configured" and falls back to the
    /// default: a cap of zero would silently serve every caller a header-only file, which is a far
    /// worse failure than ignoring a nonsensical setting.
    /// </remarks>
    protected int MaxExportRows
    {
        get
        {
            var settings = HttpContext.RequestServices.GetService<IOptions<ApplicationSettings>>()?.Value;
            var configured = settings?.MaxExportRows ?? DefaultMaxExportRows;
            return configured > 0 ? configured : DefaultMaxExportRows;
        }
    }

    /// <summary>
    /// Gets the entity type name for use in log messages.
    /// </summary>
    protected string EntityName => typeof(TEntity).Name;

    /// <summary>
    /// Returns all entities, optionally with foreign key references, child collections, and field projection.
    /// Capped at <see cref="MaxPageSize"/> results. For larger result sets, use the paged endpoint.
    /// </summary>
    /// <param name="fields">Comma-separated list of DTO property names to include (field projection). Null returns all fields.</param>
    /// <param name="includeFKs">When true, eagerly loads foreign key navigation properties.</param>
    /// <param name="includeChildren">When true, eagerly loads child collection navigation properties.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A collection of entity DTOs.</returns>
    /// <remarks>
    /// The rows are scoped by <see cref="GetReadSpecificationAsync"/>, which returns
    /// <see langword="null"/> by default and so leaves the query unscoped.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<CollectionResult<TEntityDTO>>> GetAllAsync(
        [FromQuery] string? fields = null,
        bool includeFKs = false,
        bool includeChildren = false,
        CancellationToken cancellationToken = default)
    {
        var specification = await GetReadSpecificationAsync(cancellationToken).ConfigureAwait(false);

        var result = await QueryService.GetAllAsync(
            includeFKs: includeFKs,
            includeChildren: includeChildren,
            specification: specification,
            fields: fields,
            pageNumber: 1,
            pageSize: MaxPageSize,
            asTracking: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : Ok(result.Value);
    }

    /// <summary>
    /// Returns a paged, filterable, sortable collection of entities. Pagination metadata is returned
    /// in the <c>X-Pagination</c> response header as JSON. The requested page size is clamped to
    /// <see cref="MaxPageSize"/> to prevent excessive result sets.
    /// </summary>
    /// <remarks>
    /// The rows are scoped by <see cref="GetReadSpecificationAsync"/>. The specification is ANDed
    /// with the caller's <paramref name="filters"/> by the query service rather than replacing them,
    /// so a caller cannot widen the scope by filtering: a filter naming rows the specification
    /// excludes yields an empty page instead of leaking them.
    /// </remarks>
    /// <param name="includeFKs">When true, eagerly loads foreign key navigation properties.</param>
    /// <param name="includeChildren">When true, eagerly loads child collection navigation properties.</param>
    /// <param name="sortColumn">DTO property name to sort by.</param>
    /// <param name="sortDirection">Sort direction: "asc" or "desc".</param>
    /// <param name="fields">Comma-separated list of DTO property names for field projection.</param>
    /// <param name="pageNumber">One-based page number.</param>
    /// <param name="pageSize">Number of items per page (clamped to <see cref="MaxPageSize"/>).</param>
    /// <param name="filters">Query string filters parsed by <see cref="QueryFilterModelBinder"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A paged collection of entity DTOs with pagination metadata.</returns>
    [HttpGet("paged")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<PagedCollectionResult<TEntityDTO>>> GetAllAsync(
        bool includeFKs = false,
        bool includeChildren = false,
        string? sortColumn = null,
        string? sortDirection = null,
        [FromQuery] string? fields = null,
        [Range(1, int.MaxValue)] int pageNumber = 1,
        [Range(1, int.MaxValue)] int pageSize = 10,
        [ModelBinder(typeof(QueryFilterModelBinder))] Dictionary<string, (string Operator, string Value)>? filters = null,
        CancellationToken cancellationToken = default)
    {
        pageSize = Math.Min(pageSize, MaxPageSize);

        var specification = await GetReadSpecificationAsync(cancellationToken).ConfigureAwait(false);

        var result = await QueryService.GetAllAsync(
            includeFKs: includeFKs,
            includeChildren: includeChildren,
            specification: specification,
            filters: filters,
            sortColumn: sortColumn,
            sortDirection: sortDirection,
            fields: fields,
            pageNumber: pageNumber,
            pageSize: pageSize,
            asTracking: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetValue(out var page))
            return HandleFailure(result.Errors);

        Response.AppendPaginationHeader(page.PaginationMetadata);
        return Ok(page);
    }

    /// <summary>
    /// Streams the same collection the paged endpoint serves as an RFC 4180 CSV file download,
    /// page-looping the query service server-side so a client gets the whole filtered set in one
    /// request instead of walking pages itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a distinct route rather than content negotiation.</b> Serving CSV from
    /// <c>GET /{controller}/paged</c> on an <c>Accept: text/csv</c> header would be wrong twice over
    /// in this framework: the public output-cache policy varies by query string but NOT by
    /// <c>Accept</c>, so a cached JSON body could be replayed to a CSV request; and <c>AddAPI</c> sets
    /// <c>ReturnHttpNotAcceptable = false</c>, so a negotiation miss falls back to JSON silently
    /// instead of returning 406. A separate path has neither failure mode.
    /// </para>
    /// <para>
    /// <b>Authorization.</b> This action carries no attributes of its own: it inherits whatever the
    /// concrete controller declares, so an <c>[Authorize]</c> or <c>[FeatureGate]</c> on the derived
    /// class governs the export exactly as it governs the paged read. A controller that exposes
    /// <c>paged</c> anonymously exposes <c>export</c> anonymously; that symmetry is deliberate, since
    /// the two return the same rows.
    /// </para>
    /// <para>
    /// <b>Caller gate.</b> A controller whose download is narrower than its list (the list is
    /// public, the export is staff-only, say) declares that audience once by overriding
    /// <see cref="AuthorizeExport"/> instead of overriding this action. The gate runs before anything
    /// else, and a refusal answers a 403 Problem Details (by default carrying
    /// <see cref="ExportNotPermittedErrorCode"/>) with nothing queried and nothing written.
    /// </para>
    /// <para>
    /// <b>Row ceiling and the truncation signal.</b> Every response carries
    /// <c>X-Export-Row-Limit</c> up front, and a truncated export ends with a final
    /// <c># export truncated at N rows</c> line. The ceiling cannot be reported as a
    /// response header, because it is only known after the last page is read and headers are frozen
    /// the moment the first body byte is flushed. Buffering the whole file to learn the answer first
    /// would defeat the streaming this endpoint exists for, so the marker rides in the body where it
    /// is still writable.
    /// </para>
    /// <para>
    /// <b>Child collections.</b> Unlike the paged endpoint this takes no <c>includeChildren</c>: a
    /// child collection has no faithful representation in a flat CSV cell. A controller whose DTO
    /// computes a scalar from a loaded navigation (a count of children, a parent's name) loads it
    /// through <see cref="ExportIncludeChildren"/> and <see cref="ExportIncludeFKs"/>. For the same reason the
    /// column set drops any DTO property that cannot render a faithful scalar cell (binary tokens
    /// such as <c>rowVersion</c>, and every collection-typed property), so those columns are absent
    /// rather than filled with a type name. A <c>fields=</c> request that names one of them is a
    /// validation failure, not a silent omission.
    /// </para>
    /// <para>
    /// <b>Row scoping is fail-closed.</b> The rows queried here are whatever
    /// <see cref="GetReadSpecificationAsync"/> allows, which is the same hook the list endpoints
    /// read, so an export cannot drift wider than the list it mirrors. When that hook resolves
    /// to <see langword="null"/> (the default, since <see cref="GetExportSpecification"/> is itself
    /// null by default) the export is REFUSED with a 403 carrying
    /// <see cref="ExportRowScopeRequiredErrorCode"/> and nothing is queried, unless the controller has
    /// deliberately opted in to whole-table exports through <see cref="AllowUnscopedExport"/>. A
    /// controller that forgot to scope its export therefore serves no rows rather than every row.
    /// </para>
    /// </remarks>
    /// <param name="includeFKs">When true, eagerly loads foreign key navigation properties.</param>
    /// <param name="sortColumn">DTO property name to sort by.</param>
    /// <param name="sortDirection">Sort direction: "asc" or "desc".</param>
    /// <param name="fields">Comma-separated list of DTO property names for field projection. The CSV
    /// columns are the camelCase JSON names, so the same <c>fields=</c> request produces the same
    /// column set here and on the JSON endpoints.</param>
    /// <param name="filters">Query string filters parsed by <see cref="QueryFilterModelBinder"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An empty result: the CSV has already been written to the response body. A caller the
    /// <see cref="AuthorizeExport"/> gate refuses, a failure on the FIRST page (before any byte is
    /// written), or an unscoped export the controller has not opted in to, returns Problem Details
    /// instead.</returns>
    [HttpGet("export")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<IActionResult> ExportAsync(
        bool includeFKs = false,
        string? sortColumn = null,
        string? sortDirection = null,
        [FromQuery] string? fields = null,
        [ModelBinder(typeof(QueryFilterModelBinder))] Dictionary<string, (string Operator, string Value)>? filters = null,
        CancellationToken cancellationToken = default)
    {
        // The caller gate runs first: a refused caller learns nothing about the column set or the row scope.
        var authorization = AuthorizeExport();
        if (authorization.IsFailure)
            return HandleFailure(authorization.Errors);

        var unexportableFieldErrors = EntityCsvExporter<TEntityDTO>.ValidateFields(fields);
        if (unexportableFieldErrors is not null)
            return HandleFailure(unexportableFieldErrors);

        // Resolved once, so every page of the loop is filtered by the same instance.
        var specification = await GetReadSpecificationAsync(cancellationToken).ConfigureAwait(false);

        // Fail-closed: no scope and no deliberate opt-in means no rows, never the whole table.
        if (specification is null && !AllowUnscopedExport)
            return HandleFailure([UnscopedExportRefused()]);

        var maxExportRows = MaxExportRows;
        var pageSize = Math.Max(1, MaxPageSize);

        var written = await EntityCsvExporter<TEntityDTO>.WriteAsync(
            Response.Body,
            (pageNumber, token) => QueryService.GetAllAsync(
                includeFKs: includeFKs || ExportIncludeFKs,
                includeChildren: ExportIncludeChildren,
                specification: specification,
                filters: filters,
                sortColumn: sortColumn,
                sortDirection: sortDirection,
                fields: fields,
                pageNumber: pageNumber,
                pageSize: pageSize,
                asTracking: false,
                cancellationToken: token),
            pageSize,
            maxExportRows,
            fields,
            beginResponse: () => BeginExportResponse(maxExportRows),
            onFailureAfterStart: LogExportPageFailure,
            cancellationToken).ConfigureAwait(false);

        // A failure here is the FIRST page's: nothing has been written, so Problem Details still works.
        return written.IsFailure ? HandleFailure(written.Errors) : new EmptyResult();
    }

    /// <summary>
    /// Returns a lightweight id/name collection suitable for populating dropdowns and autocomplete controls.
    /// </summary>
    /// <param name="nameProperty">The DTO property name to use as the display label in each lookup entry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A collection of <see cref="BaseLookup{TIdentifierType}"/> entries.</returns>
    /// <remarks>
    /// The lookup contract takes a predicate rather than a specification, so the scope from
    /// <see cref="GetReadSpecificationAsync"/> travels as its <c>Criteria</c> expression. A null
    /// specification passes a null predicate, which leaves the query unscoped.
    /// A dropdown that lists what the list endpoint hides would be an existence
    /// oracle of its own, which is why this action reads the same hook as the rest.
    /// </remarks>
    [HttpGet("lookup")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<CollectionResult<BaseLookup<TIdentifierType>>>> GetAllForLookupAsync(
        [Required] string nameProperty,
        CancellationToken cancellationToken = default)
    {
        var specification = await GetReadSpecificationAsync(cancellationToken).ConfigureAwait(false);

        var result = await QueryService.GetAllForLookupAsync(
            nameProperty,
            where: specification?.Criteria,
            asTracking: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return !result.TryGetValue(out var lookups)
            ? HandleFailure(result.Errors)
            : Ok(
                new CollectionResult<BaseLookup<TIdentifierType>>
                {
                    Items = [.. lookups]
                });
    }

    /// <summary>
    /// Returns a single entity by its identifier.
    /// </summary>
    /// <param name="id">The entity identifier.</param>
    /// <param name="includeFKs">When true (default), eagerly loads foreign key navigation properties.</param>
    /// <param name="includeChildren">When true, eagerly loads child collection navigation properties.</param>
    /// <param name="fields">Comma-separated list of DTO property names for field projection.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The entity DTO if found; otherwise a 404 Problem Details response.</returns>
    /// <remarks>
    /// The read is scoped by <see cref="GetReadSpecificationAsync"/>, and a row the specification
    /// excludes is a <b>404</b>, not a 403: the specification narrows the query, so the row is
    /// simply not there to find. Answering "forbidden" would confirm that the id exists, turning a
    /// scoped read into an existence oracle a caller could walk.
    /// </remarks>
    [HttpGet("{id}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<TEntityDTO>> GetByIdAsync(
        TIdentifierType id,
        bool includeFKs = true,
        bool includeChildren = false,
        [FromQuery] string? fields = null,
        CancellationToken cancellationToken = default)
    {
        var specification = await GetReadSpecificationAsync(cancellationToken).ConfigureAwait(false);

        var result = await QueryService.GetByIdAsync(
            id,
            includeFKs,
            includeChildren,
            specification: specification,
            fields: fields,
            asTracking: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.IsFailure)
            return HandleFailure(result.Errors);

        SetConcurrencyETag(result.Value);
        return Ok(result.Value);
    }

    /// <summary>
    /// Returns one keyset ("seek") page of entities: the rows after <paramref name="cursor"/>, ordered by
    /// <paramref name="sortColumn"/> with <c>Id</c> as tie-break, plus the cursor of the next page.
    /// Opt-in: the action exists only on a controller carrying <see cref="SupportsCursorPagingAttribute"/>.
    /// </summary>
    /// <param name="sortColumn">DTO property name to sort by, or null to page by <c>Id</c> alone.</param>
    /// <param name="sortDirection">Sort direction: "asc" or "desc".</param>
    /// <param name="cursor">The opaque cursor of the previous page, or null for the first page.</param>
    /// <param name="pageSize">Number of items per page (clamped to <see cref="MaxPageSize"/>).</param>
    /// <param name="filters">Query string filters parsed by <see cref="QueryFilterModelBinder"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The page and its next cursor (null on the last page), or Problem Details.</returns>
    /// <remarks>
    /// The rows are scoped by <see cref="GetReadSpecificationAsync"/> and narrowed by <paramref name="filters"/> before the
    /// keyset, validated as on the paged endpoint (the same 400). The cursor does not carry the filters: send the same
    /// filters with every page. No total, pagination header, field projection or includes; a bad cursor or sort column is a 400.
    /// </remarks>
    [HttpGet("cursor")]
    [OptInAction(typeof(SupportsCursorPagingAttribute))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<KeysetCollectionResult<TEntityDTO>>> GetCursorPageAsync(
        string? sortColumn = null,
        string? sortDirection = null,
        string? cursor = null,
        [Range(1, int.MaxValue)] int pageSize = 10,
        [ModelBinder(typeof(QueryFilterModelBinder))] Dictionary<string, (string Operator, string Value)>? filters = null,
        CancellationToken cancellationToken = default)
    {
        var direction = QueryFieldService.ValidateSortDirection(sortDirection);
        if (direction.IsFailure)
            return HandleFailure(direction.Errors);

        var descending = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);
        var specification = await GetReadSpecificationAsync(cancellationToken).ConfigureAwait(false);

        var result = await QueryService.GetPageByCursorAsync(
            new KeysetPageRequest(Math.Min(pageSize, MaxPageSize), sortColumn, descending, cursor) { Filters = filters },
            specification,
            cancellationToken).ConfigureAwait(false);

        return result.TryGetValue(out var page)
            ? Ok(page)
            : HandleFailure(result.Errors);
    }

    /// <summary>
    /// Returns one page of the change feed: the rows changed at or after <paramref name="since"/>, ordered
    /// by <c>(LastModifiedOn, Id)</c> ascending, each an upsert carrying the DTO or a tombstone for a
    /// soft-deleted row. Opt-in: the action exists only on a controller carrying
    /// <see cref="SupportsChangeFeedAttribute"/>.
    /// </summary>
    /// <param name="since">The inclusive lower bound (ISO-8601, UTC), or null for every row.</param>
    /// <param name="cursor">The opaque cursor of the previous page, or null for the first page.</param>
    /// <param name="pageSize">Number of changes per page (clamped to <see cref="MaxPageSize"/>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The page of changes and its next cursor, or Problem Details.</returns>
    /// <remarks>
    /// <para>
    /// The rows are scoped by <see cref="GetReadSpecificationAsync"/>; the tenant filter stays in force.
    /// A client pages with the same <paramref name="since"/> until the next cursor is null, then keeps the
    /// largest <c>changedOn</c> as its next <paramref name="since"/>; the bound is inclusive, so boundary
    /// rows come again and are applied idempotently by id and row version.
    /// </para>
    /// <para>
    /// A row that left the read scope without being deleted yields no tombstone.
    /// </para>
    /// </remarks>
    [HttpGet("changes")]
    [OptInAction(typeof(SupportsChangeFeedAttribute))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<KeysetCollectionResult<EntityChange<TEntityDTO, TIdentifierType>>>> GetChangesAsync(
        DateTime? since = null,
        string? cursor = null,
        [Range(1, int.MaxValue)] int pageSize = 100,
        CancellationToken cancellationToken = default)
    {
        pageSize = Math.Min(pageSize, MaxPageSize);

        var specification = await GetReadSpecificationAsync(cancellationToken).ConfigureAwait(false);

        var result = await QueryService.GetChangesSinceAsync(since, cursor, pageSize, specification, cancellationToken)
            .ConfigureAwait(false);

        return result.TryGetValue(out var page)
            ? Ok(page)
            : HandleFailure(result.Errors);
    }

    /// <summary>
    /// Extends <see cref="ApiControllerBase.HandleFailure"/> by logging the first error at Warning level
    /// before delegating to the base implementation for Problem Details generation.
    /// </summary>
    /// <param name="errors">The domain errors to convert.</param>
    /// <returns>An <see cref="ObjectResult"/> containing a <see cref="ProblemDetails"/> payload.</returns>
    protected override ObjectResult HandleFailure(IEnumerable<Error> errors)
    {
        var errorList = errors?.ToList() ?? [];
        if (errorList.Count > 0 && Logger.IsEnabled(LogLevel.Warning))
        {
            var firstError = errorList[0];
            Logger.LogWarning(
                "Operation failed for {EntityName}: {ErrorCode} - {ErrorMessage}",
                EntityName,
                SingleLine(firstError.Code),
                SingleLine(firstError.Message));
        }

        return base.HandleFailure(errorList);
    }

    /// <summary>
    /// The value with every carriage return and line feed removed, so a logged message is always
    /// one line whatever the sink.
    /// </summary>
    private static string? SingleLine(string? value) =>
        value?.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// Row ceiling used by <see cref="ExportAsync"/> when no host setting supplies one. Matches
    /// <see cref="ApplicationSettings.MaxExportRows"/>'s own default so an unconfigured host and a
    /// default-configured host behave identically.
    /// </summary>
    protected const int DefaultMaxExportRows = 100_000;

    /// <summary>The media type <see cref="ExportAsync"/> serves.</summary>
    public const string CsvContentType = "text/csv; charset=utf-8";

    /// <summary>
    /// Response header naming the row ceiling in force for this export. Always sent, so a client can
    /// tell "exactly at the limit" from "coincidentally that many rows" without parsing the body.
    /// </summary>
    public const string ExportRowLimitHeaderName = "X-Export-Row-Limit";

    /// <summary>
    /// Error code of the 403 <see cref="ExportAsync"/> answers when the read specification resolves to
    /// <see langword="null"/> and the controller has not opted in through <see cref="AllowUnscopedExport"/>.
    /// </summary>
    public const string ExportRowScopeRequiredErrorCode = "Export.RowScopeRequired";

    /// <summary>
    /// Error code of the 403 <see cref="ExportNotPermitted"/> builds, the refusal a controller's
    /// <see cref="AuthorizeExport"/> override returns for a caller outside the export audience.
    /// </summary>
    public const string ExportNotPermittedErrorCode = "Export.NotPermitted";

    /// <summary>
    /// The caller gate <see cref="ExportAsync"/> checks before anything else. Defaults to success, so
    /// a controller that overrides nothing exports to exactly the callers its attributes admit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Override it where the download is narrower than the list it mirrors, typically
    /// <c>=&gt; IsPrivileged ? Result.Success() : ExportNotPermitted();</c>, or by returning an
    /// existing gate's own <see cref="Result"/> (an ownership check, say) so its error code survives.
    /// A failure is answered through <see cref="ApiControllerBase.HandleFailure(IEnumerable{Error})"/>,
    /// so a <see cref="ErrorType.Forbidden"/> error becomes a 403 Problem Details, and nothing is
    /// validated, queried or written.
    /// </para>
    /// <para>
    /// It is read per request, so it may depend on the principal. It decides WHO may export; which
    /// rows they get stays with <see cref="GetReadSpecificationAsync"/> and
    /// <see cref="AllowUnscopedExport"/>.
    /// </para>
    /// </remarks>
    /// <returns>Success to let the export proceed, or the failure to answer instead.</returns>
    protected virtual Result AuthorizeExport() => Result.Success();

    /// <summary>
    /// Builds the standard refusal for an <see cref="AuthorizeExport"/> override: a
    /// <see cref="ErrorType.Forbidden"/> error carrying <see cref="ExportNotPermittedErrorCode"/>.
    /// </summary>
    /// <returns>The refusal error; it converts implicitly to a failed <see cref="Result"/>.</returns>
    protected Error ExportNotPermitted() =>
        Error.Forbidden(
            ExportNotPermittedErrorCode,
            "You are not permitted to export this data.",
            nameof(ExportAsync),
            EntityName);

    /// <summary>
    /// Gets a value indicating whether <see cref="ExportAsync"/> may stream the WHOLE table when
    /// <see cref="GetReadSpecificationAsync"/> resolves to <see langword="null"/>. Defaults to
    /// <see langword="false"/>: the export is fail-closed, so a controller that never declared a row scope
    /// refuses the export instead of handing every caller every row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Override it to <see langword="true"/> only on a controller whose rows are genuinely visible to
    /// every caller allowed to reach the endpoint (reference data, a catalog, an admin-only table
    /// already behind a role gate). It is read per request, so it may depend on the principal, for
    /// example <c>User.IsInRole("Admin")</c> when the read hook returns <see langword="null"/> for an
    /// administrator and a specification for everyone else.
    /// </para>
    /// <para>
    /// A non-null specification is always honored and never consults this property: a scoped export
    /// needs no opt-in.
    /// </para>
    /// </remarks>
    protected virtual bool AllowUnscopedExport => false;

    /// <summary>
    /// Whether <see cref="ExportAsync"/> loads child collection navigations for every page. Defaults
    /// to <see langword="false"/>. Override it to <see langword="true"/> when a DTO column is computed
    /// from a loaded child collection (a count of children, say); the collections themselves still
    /// earn no CSV column.
    /// </summary>
    protected virtual bool ExportIncludeChildren => false;

    /// <summary>
    /// Whether <see cref="ExportAsync"/> loads foreign-key navigations for every page, on top of the
    /// request's own <c>includeFKs</c> value. Defaults to <see langword="false"/>. Override it to
    /// <see langword="true"/> when a DTO column is computed from a loaded parent (its name, say).
    /// </summary>
    protected virtual bool ExportIncludeFKs => false;

    /// <summary>
    /// Gets the file name stem for an export download: the routed controller name (so
    /// <c>ProductsController</c> downloads <c>Products-...csv</c>), falling back to the entity type
    /// name in the degenerate case of a controller class named nothing else.
    /// </summary>
    /// <remarks>
    /// Derived from the concrete type name rather than read out of <c>RouteData</c>, because that is
    /// precisely what the <c>[controller]</c> route token resolves to, and it stays correct when the
    /// action is invoked outside a routed request.
    /// </remarks>
    protected virtual string ExportFileNamePrefix
    {
        get
        {
            const string suffix = "Controller";

            var typeName = GetType().Name;
            var stem = typeName.EndsWith(suffix, StringComparison.Ordinal)
                ? typeName[..^suffix.Length]
                : typeName;

            return string.IsNullOrWhiteSpace(stem) ? EntityName : stem;
        }
    }

    /// <summary>
    /// Gets the specification every read action applies: both <see cref="GetAllAsync(string, bool, bool, CancellationToken)"/>
    /// overloads, <see cref="GetAllForLookupAsync"/>, <see cref="GetByIdAsync"/>, <see cref="ExportAsync"/>,
    /// <see cref="GetCursorPageAsync"/> and <see cref="GetChangesAsync"/>. Returns the scope of a registered <see cref="Application.UseCases.Crud.Scoping.IEntityScopeProvider{TEntity, TIdentifierType}"/> by default (the one the write handlers apply), else <see cref="GetExportSpecification"/>, itself
    /// <see langword="null"/>, so a controller that overrides neither queries its JSON read endpoints
    /// unscoped, while its export is refused unless
    /// <see cref="AllowUnscopedExport"/> opts in.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The specification the read is filtered by, or <see langword="null"/> for an unscoped read.</returns>
    /// <remarks>
    /// <para>
    /// <b>Why asynchronous.</b> Row scoping is rarely a pure function of the current principal: it
    /// is resolved through a query handler, a claim lookup that hits a store, a tenancy read. A
    /// synchronous hook would force every such controller to override every read action by hand purely to
    /// get an <see langword="await"/> in before the query, which is exactly the duplication (and the
    /// export-drifts-from-the-list hazard) this hook avoids. An override that has nothing to await
    /// returns <c>ValueTask.FromResult(...)</c> and allocates nothing.
    /// </para>
    /// <para>
    /// <b>How it composes.</b> The specification never replaces the caller's own filtering: the
    /// query service ANDs it with the <c>filters</c> dictionary and the <c>fields</c> projection, so
    /// a caller can only narrow what the specification already allows. The lookup endpoint has no
    /// specification parameter, so it receives the same scope as the specification's <c>Criteria</c>
    /// predicate.
    /// </para>
    /// <para>
    /// <b>What a rejected row looks like.</b> A scoped <see cref="GetByIdAsync"/> that filters the
    /// row out returns <b>404</b>, not 403: the row is absent from the query, and a "forbidden"
    /// answer would confirm the id exists.
    /// </para>
    /// <para>
    /// Called once per request, before the first query, so one instance filters every page of an
    /// export loop. Return a specification that is safe to reuse across those queries.
    /// </para>
    /// </remarks>
    protected virtual ValueTask<Specification<TEntity, TIdentifierType>?> GetReadSpecificationAsync(
        CancellationToken cancellationToken) =>
        Scoping.EntityReadScope.ForAsync<TEntity, TIdentifierType>(HttpContext, GetExportSpecification, cancellationToken);

    /// <summary>
    /// Gets the specification <see cref="ExportAsync"/> applies to every page it streams. Returns
    /// <see langword="null"/> by default, which leaves the JSON read endpoints unscoped and makes the
    /// export refuse (fail-closed) unless <see cref="AllowUnscopedExport"/> opts in.
    /// </summary>
    /// <returns>The specification every export page is filtered by, or <see langword="null"/> for no scope.</returns>
    /// <remarks>
    /// <para>
    /// The synchronous half of <see cref="GetReadSpecificationAsync"/>, which returns this by
    /// default when no <see cref="Application.UseCases.Crud.Scoping.IEntityScopeProvider{TEntity, TIdentifierType}"/>
    /// is registered; a registered provider's scope wins and this hook is not consulted.
    /// A controller that can build its scope without awaiting anything overrides this one
    /// and gets all seven read actions scoped; a controller that needs an <see langword="await"/> overrides
    /// <see cref="GetReadSpecificationAsync"/> instead, and then this hook is no longer consulted
    /// (the override replaces the default that called it).
    /// </para>
    /// <para>
    /// A controller whose list endpoints row-scope reads (an ownership specification, a tenancy
    /// predicate, anything that decides which rows this caller may see) MUST override one of the two,
    /// so <c>/export</c> shows exactly what the list shows. Leaving both at the default on such a
    /// controller makes the export refuse (fail-closed) rather than hand every caller the whole table.
    /// </para>
    /// <para>
    /// A controller that overrides this needs no privileged-role gate on the export to keep callers
    /// apart: with the specification in force it is the query, not the role, that keeps one caller out
    /// of another caller's rows, and an owner can export their own data.
    /// </para>
    /// </remarks>
    protected virtual Specification<TEntity, TIdentifierType>? GetExportSpecification() => null;

    /// <summary>
    /// Builds the fail-closed refusal <see cref="ExportAsync"/> returns when no row scope resolved and the
    /// controller has not opted in through <see cref="AllowUnscopedExport"/>.
    /// </summary>
    /// <returns>A <see cref="ErrorType.Forbidden"/> error carrying <see cref="ExportRowScopeRequiredErrorCode"/>.</returns>
    private Error UnscopedExportRefused() =>
        Error.Forbidden(
            ExportRowScopeRequiredErrorCode,
            $"Export of {EntityName} is refused: the controller declares no row scope. Register an IEntityScopeProvider, or override GetReadSpecificationAsync or GetExportSpecification, to scope the rows, or override AllowUnscopedExport to export the whole table deliberately.",
            nameof(ExportAsync),
            EntityName);

    /// <summary>
    /// Sets the response status headers for an export, before the first body byte goes out.
    /// </summary>
    /// <param name="maxExportRows">The row ceiling in force, advertised as <see cref="ExportRowLimitHeaderName"/>.</param>
    private void BeginExportResponse(int maxExportRows)
    {
        var timeProvider = HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;

        Response.ContentType = CsvContentType;
        Response.Headers.ContentDisposition = $"attachment; filename=\"{BuildExportFileName(timeProvider.GetUtcNow())}\"";
        Response.Headers.Append(ExportRowLimitHeaderName, maxExportRows.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Builds the download file name: <c>{controller}-{yyyyMMddTHHmmssZ}.csv</c>. The timestamp is UTC
    /// in a basic-format ISO 8601 shape (no separators, so it is legal in a file name on every OS) and
    /// invariant, so exports sort chronologically by name in any locale.
    /// </summary>
    /// <param name="timestamp">When the export was produced.</param>
    /// <returns>The file name offered in the Content-Disposition header.</returns>
    protected virtual string BuildExportFileName(DateTimeOffset timestamp) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{ExportFileNamePrefix}-{timestamp.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}.csv");

    /// <summary>
    /// Logs a query failure that arrived after the export body had already started, where
    /// <see cref="HandleFailure"/> is no longer an option.
    /// </summary>
    /// <param name="errors">The errors reported by the query service.</param>
    /// <param name="rowsWritten">How many data rows had been written.</param>
    private void LogExportPageFailure(IReadOnlyList<Error> errors, int rowsWritten)
    {
        if (!Logger.IsEnabled(LogLevel.Warning))
            return;

        var firstError = errors.Count > 0 ? errors[0] : null;
        Logger.LogWarning(
            "Export of {EntityName} stopped after {RowCount} rows: {ErrorCode} - {ErrorMessage}",
            EntityName,
            rowsWritten,
            SingleLine(firstError?.Code),
            SingleLine(firstError?.Message));
    }
}
