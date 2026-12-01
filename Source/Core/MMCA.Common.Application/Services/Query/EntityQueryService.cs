using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Filtering;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;

namespace MMCA.Common.Application.Services.Query;

/// <summary>
/// Generic query service that provides filtered, sorted, paginated, and field-projected
/// reads for any entity. Orchestrates a multi-step pipeline:
/// <list type="number">
///   <item>Validate incoming parameters (fields, sort, filters)</item>
///   <item>Build navigation metadata (supported vs unsupported includes)</item>
///   <item>Execute the query pipeline (include, filter, sort, paginate, project)</item>
///   <item>Map entities to DTOs and shape output fields</item>
/// </list>
/// Subclasses can override <see cref="DTOToEntityPropertyMap"/> to support filtering/sorting
/// on DTO property names that differ from entity property names.
/// </summary>
/// <typeparam name="TEntity">The domain entity type.</typeparam>
/// <typeparam name="TEntityDTO">The DTO type returned to consumers.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
public class EntityQueryService<TEntity, TEntityDTO, TIdentifierType>(
    IUnitOfWork unitOfWork,
    INavigationMetadataProvider navigationMetadataProvider,
    IEntityQueryPipeline queryPipeline,
    IEntityDTOMapper<TEntity, TEntityDTO, TIdentifierType> dtoMapper,
    INavigationPopulator<TEntity> navigationPopulator)
    : IEntityQueryService<TEntity, TEntityDTO, TIdentifierType>
    where TEntity : AuditableBaseEntity<TIdentifierType>
    where TEntityDTO : IBaseDTO<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>Gets the unit of work for subclass use (e.g. custom queries).</summary>
    protected IUnitOfWork UnitOfWork { get; } = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
    private INavigationMetadataProvider NavigationMetadataProvider { get; } = navigationMetadataProvider ?? throw new ArgumentNullException(nameof(navigationMetadataProvider));
    private IEntityQueryPipeline QueryPipeline { get; } = queryPipeline ?? throw new ArgumentNullException(nameof(queryPipeline));

    /// <summary>
    /// Initializes the service with a DTO projector, enabling the server-side projection path for
    /// list reads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is a second constructor rather than an optional parameter on the first because
    /// <c>Microsoft.Extensions.DependencyInjection</c> has no notion of an optional dependency: a
    /// single constructor naming a service nobody registered fails to resolve, default value or not.
    /// With two constructors the container picks the longer one when an
    /// <see cref="IEntityDTOProjector{TEntity, TEntityDTO, TIdentifierType}"/> is registered and the
    /// shorter one when it is not, and there is no ambiguity because one parameter set is a strict
    /// superset of the other. Existing subclasses that chain to the five-argument constructor keep
    /// compiling untouched.
    /// </para>
    /// </remarks>
    /// <param name="unitOfWork">The unit of work.</param>
    /// <param name="navigationMetadataProvider">The navigation metadata provider.</param>
    /// <param name="queryPipeline">The query pipeline.</param>
    /// <param name="dtoMapper">The DTO mapper (still used for by-id reads and the fallback path).</param>
    /// <param name="navigationPopulator">The navigation populator.</param>
    /// <param name="dtoProjector">The DTO projector enabling projection pushdown on list reads.</param>
    public EntityQueryService(
        IUnitOfWork unitOfWork,
        INavigationMetadataProvider navigationMetadataProvider,
        IEntityQueryPipeline queryPipeline,
        IEntityDTOMapper<TEntity, TEntityDTO, TIdentifierType> dtoMapper,
        INavigationPopulator<TEntity> navigationPopulator,
        IEntityDTOProjector<TEntity, TEntityDTO, TIdentifierType> dtoProjector)
        : this(unitOfWork, navigationMetadataProvider, queryPipeline, dtoMapper, navigationPopulator)
        => DTOProjector = dtoProjector ?? throw new ArgumentNullException(nameof(dtoProjector));

    /// <summary>
    /// Gets the optional DTO projector. When present, list reads that qualify are served by
    /// server-side projection instead of materialize-then-map; when null every read uses
    /// <see cref="DTOMapper"/>.
    /// </summary>
    protected IEntityDTOProjector<TEntity, TEntityDTO, TIdentifierType>? DTOProjector { get; }

    /// <summary>Gets the read repository. Override to provide a custom repository (e.g. with query filters).</summary>
    protected virtual IReadRepository<TEntity, TIdentifierType> Repository { get; } = unitOfWork.GetReadRepository<TEntity, TIdentifierType>();

    /// <inheritdoc />
    public IEntityDTOMapper<TEntity, TEntityDTO, TIdentifierType> DTOMapper { get; } = dtoMapper ?? throw new ArgumentNullException(nameof(dtoMapper));

    /// <summary>Gets the navigation populator for manually loading unsupported navigations.</summary>
    public INavigationPopulator<TEntity> NavigationPopulator { get; } = navigationPopulator ?? throw new ArgumentNullException(nameof(navigationPopulator));

    /// <summary>
    /// Maps DTO property names to entity property paths for filtering and sorting.
    /// Override in subclasses when DTO field names differ from entity properties
    /// (e.g. <c>"CategoryName" -> "Category.Name"</c>).
    /// </summary>
    /// <remarks>
    /// Keys always match a client name case-insensitively, whatever comparer the override was
    /// built with: the service reads the map through a case-insensitive copy made once per map
    /// instance, so a static map is copied once per process. An override whose comparer is
    /// already <see cref="StringComparer.OrdinalIgnoreCase"/> is used as is. Two keys that differ
    /// only by case are a configuration error and throw <see cref="InvalidOperationException"/>
    /// on the first query.
    /// </remarks>
    protected virtual IReadOnlyDictionary<string, string> DTOToEntityPropertyMap { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <see cref="DTOToEntityPropertyMap"/> as every lookup in this service reads it: keyed
    /// case-insensitively, as the field contract, the entity fallback and validation already are.
    /// </summary>
    private IReadOnlyDictionary<string, string> PropertyMap
        => field ??= ToCaseInsensitive(DTOToEntityPropertyMap);

    private static IReadOnlyDictionary<string, string> ToCaseInsensitive(IReadOnlyDictionary<string, string> map)
        => IsCaseInsensitive(map) ? map : CaseInsensitiveMaps.GetValue(map, CopyCaseInsensitive);

    private static IReadOnlyDictionary<string, string> CopyCaseInsensitive(IReadOnlyDictionary<string, string> map)
    {
        var copy = new Dictionary<string, string>(map.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in map)
        {
            if (!copy.TryAdd(key, value))
            {
                throw new InvalidOperationException(
                    $"DTOToEntityPropertyMap of {typeof(TEntity).Name} declares keys that differ only by case ('{key}').");
            }
        }

        return copy.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsCaseInsensitive(IReadOnlyDictionary<string, string> map) => map switch
    {
        Dictionary<string, string> dictionary => ReferenceEquals(dictionary.Comparer, StringComparer.OrdinalIgnoreCase),
        FrozenDictionary<string, string> frozen => ReferenceEquals(frozen.Comparer, StringComparer.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>
    /// The contract a client-supplied sort column, filter key or lookup name property must belong
    /// to. Defaults to <typeparamref name="TEntityDTO"/>'s own property names, so a caller can only
    /// order, filter and project by data the response actually carries
    /// (SEC-Common-24, SEC-Common-25, SEC-ADC-09).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Names covered by <see cref="DTOToEntityPropertyMap"/> are unaffected: the map is
    /// server-authored, so its entries stay the escape hatch for a navigation path or a Dynamic LINQ
    /// expression that no DTO property matches.
    /// </para>
    /// <para>
    /// Override to NARROW the contract (<c>QueryFieldContract.ForNames</c>) for a DTO that declares
    /// a field the mapper redacts per role: a declared-but-redacted field is still orderable
    /// otherwise, which discloses its total order. Returning <see langword="null"/> restores the
    /// pre-hardening behaviour of resolving client names against the ENTITY, and should be a
    /// deliberate, documented decision rather than a convenience.
    /// </para>
    /// </remarks>
    protected virtual QueryFieldContract? FieldContract { get; } = QueryFieldContract.For<TEntityDTO>();

    /// <summary>
    /// The name properties <see cref="GetAllForLookupAsync"/> will project. Defaults to
    /// <see cref="FieldContract"/>, so a lookup can only surface a column the DTO declares
    /// (SEC-Common-24): without this gate, <c>?nameProperty=</c> would project ANY public entity
    /// property for every row.
    /// </summary>
    /// <remarks>
    /// Override with <c>QueryFieldContract.ForNames</c> to pin the lookup to the one or two columns
    /// it is meant to label rows with, which is stricter still.
    /// </remarks>
    protected virtual QueryFieldContract? LookupNameContract => FieldContract;

    private const string IdField = "Id";

    // Cached TypeConverter per identifier type: the by-id fast path parses the string id into the
    // typed key without per-call reflection. A type with no usable string converter simply misses
    // the fast path and uses the pipeline.
    private static readonly ConcurrentDictionary<Type, TypeConverter?> IdConverterCache = new();

    // Case-insensitive copies of DTOToEntityPropertyMap overrides, keyed by the override's own
    // instance: a static map is copied once per process, an instance map is collected with it.
    private static readonly ConditionalWeakTable<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> CaseInsensitiveMaps = [];

    /// <summary>
    /// Attempts the keyed by-id fast path: for a plain primary-key lookup (no field projection, no
    /// specification, default id field, no cross-source navigations) it issues a single
    /// <c>TOP 1 WHERE Id = @id</c> via the repository's include overload, skipping the
    /// dynamic-filter pipeline (which parses a string predicate and emits <c>TOP 1000</c> + a
    /// client-side <c>FirstOrDefault</c>). That overload runs on the filtered
    /// <c>TableNoTracking</c>, so soft-delete query filters still apply (unlike <c>FindAsync</c>,
    /// which bypasses them). Returns <see langword="null"/> when the request is not a plain key
    /// lookup or the id is not convertible, so the caller uses the pipeline.
    /// </summary>
    private async Task<Result<TEntity>?> TryGetByIdFastPathAsync(
        string idValue,
        string? idField,
        bool includeFKs,
        bool includeChildren,
        ISpecification<TEntity, TIdentifierType>? specification,
        string? fields,
        bool asTracking,
        CancellationToken cancellationToken)
    {
        if (!TryGetFastPathIncludes(idField, includeFKs, includeChildren, specification, fields, out var includes)
            || !TryConvertId(idValue, out var typedId))
        {
            return null;
        }

        var entity = await Repository.GetByIdAsync(typedId, includes, asTracking, cancellationToken).ConfigureAwait(false);
        return entity is null
            ? Result.Failure<TEntity>(Error.NotFound.WithSource(nameof(GetByIdAsync)).WithTarget(typeof(TEntity).Name))
            : Result.Success(entity);
    }

    /// <summary>
    /// Whether the request is a primary-key lookup the fast path can serve, and if so which
    /// navigations it must eager-load.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Requested includes do not disqualify the request. The repository's include overload applies
    /// the same <c>Include</c> calls the pipeline would, and auto-applies <c>AsSplitQuery</c> when
    /// any of them is a child collection, so the two produce the same result for a keyed read.
    /// Disqualifying on includes would leave the fast path unreachable for every entity that declares
    /// a navigation, because the REST by-id action defaults <c>includeFKs</c> to true: those reads
    /// would fall back to the dynamic-filter pipeline and emit <c>TOP 1000</c> plus a client-side
    /// <c>FirstOrDefault</c> where a keyed <c>TOP 1 WHERE Id = @id</c> does.
    /// </para>
    /// <para>
    /// Unsupported includes still do disqualify: those are cross-source navigations that only the
    /// pipeline's <c>INavigationPopulator</c> can batch-load, since no single query spans the
    /// physical sources.
    /// </para>
    /// </remarks>
    private bool TryGetFastPathIncludes(
        string? idField,
        bool includeFKs,
        bool includeChildren,
        ISpecification<TEntity, TIdentifierType>? specification,
        string? fields,
        out IReadOnlyList<string> includes)
    {
        includes = [];

        if (fields is not null
            || specification is not null
            || idField is not null && !string.Equals(idField, IdField, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!includeFKs && !includeChildren)
        {
            return true;
        }

        var metadata = NavigationMetadataProvider.BuildIncludes<TEntity>(includeFKs, includeChildren);
        if (metadata.UnsupportedIncludes.Count != 0)
        {
            return false;
        }

        includes = [.. metadata.SupportedIncludes.Select(nav => nav.PropertyName)];
        return true;
    }

    /// <summary>
    /// Converts the string id to <typeparamref name="TIdentifierType"/> for the keyed fast path.
    /// Returns <see langword="false"/> (so the caller falls back to the pipeline) when the value is
    /// not convertible, preserving the pipeline's tolerance of malformed ids.
    /// </summary>
    private static bool TryConvertId(string idValue, out TIdentifierType id)
    {
        id = default!;
        var converter = IdConverterCache.GetOrAdd(typeof(TIdentifierType), static t =>
        {
            var c = TypeDescriptor.GetConverter(t);
            return c.CanConvertFrom(typeof(string)) ? c : null;
        });

        if (converter is null)
            return false;

        try
        {
            if (converter.ConvertFromString(null, CultureInfo.InvariantCulture, idValue) is TIdentifierType converted)
            {
                id = converted;
                return true;
            }
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or ArgumentException)
        {
            // Malformed id for this key type: fall back to the pipeline path.
        }

        return false;
    }

    /// <inheritdoc />
    public virtual Task<Result<PagedCollectionResult<object>>> GetAllAsync(
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        string? fields = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
        => GetAllAsync(
            includeFKs: includeFKs,
            includeChildren: includeChildren,
            specification: specification,
            filters: null,
            sortColumn: null,
            sortDirection: null,
            fields: fields,
            pageNumber: null,
            pageSize: null,
            asTracking: asTracking,
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    public virtual async Task<Result<PagedCollectionResult<object>>> GetAllAsync(
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        Dictionary<string, (string Operator, string Value)>? filters = null,
        string? sortColumn = null,
        string? sortDirection = null,
        string? fields = null,
        int? pageNumber = null,
        int? pageSize = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
    {
        // Step 1: Validate all query parameters upfront before touching the database
        var navigationMetadata = NavigationMetadataProvider.BuildIncludes<TEntity>(includeFKs, includeChildren);
        var shape = specification as QuerySpecification<TEntity, TIdentifierType>;
        var project = CanProject(navigationMetadata, asTracking || shape?.AsTracking == true);

        var validateResult = Result.Combine(
            ValidateFields(fields, project),
            QueryFieldService.ValidateSortColumn<TEntity>(sortColumn, PropertyMap, FieldContract),
            QueryFieldService.ValidateSortDirection(sortDirection),
            QueryFilterService.ValidateFilters<TEntity>(filters, PropertyMap, FieldContract)
            );
        if (validateResult.IsFailure)
        {
            var errors = validateResult.Errors
                .Select(e => e with
                {
                    Source = nameof(GetAllAsync),
                    Target = typeof(TEntity).Name
                })
                .ToList();

            return Result.Failure<PagedCollectionResult<object>>(errors);
        }

        // Step 2: Execute the query pipeline (includes, filters, sort, pagination, field selection).
        // A specification scopes the BASE query through the repository (QueryFor: criteria,
        // soft-delete scope, includes, tracking), so none of its shape is lost on the way in. Its
        // ordering is only the default for a request that names no sort, and its own Skip/Take is
        // never applied here: the request pages a list read, and TotalCount counts the filtered set
        // before that page is taken.
        var parameters = new EntityQueryParameters<TEntity>
        {
            DefaultOrdering = shape?.OrderBy,
            Filters = filters,
            SortColumn = sortColumn,
            SortDirection = sortDirection,
            Fields = fields,
            PageNumber = pageNumber,
            PageSize = pageSize,
            IncludeFKs = includeFKs,
            IncludeChildren = includeChildren,
            DTOToEntityPropertyMap = PropertyMap,
            FieldContract = FieldContract
        };

        var baseQuery = ListBaseQuery(specification, asTracking);

        IReadOnlyCollection<TEntityDTO> pagedDTOs;
        int totalItemCount;

        if (project)
        {
            // Projection pushdown: the provider selects the DTO's columns directly, so nothing is
            // materialized as an entity and DTOMapper is never involved.
            (pagedDTOs, totalItemCount) = await QueryPipeline
                .ExecuteProjectedAsync<TEntity, TEntityDTO, TIdentifierType>(
                    baseQuery,
                    parameters,
                    DTOProjector!.ProjectTo,
                    cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var (entities, entityTotal) = await QueryPipeline.ExecuteAsync<TEntity, TIdentifierType>(
                baseQuery,
                navigationMetadata,
                parameters,
                NavigationPopulator.PopulateAsync,
                cancellationToken).ConfigureAwait(false);

            totalItemCount = entityTotal;
            pagedDTOs = DTOMapper.MapToDTOs(entities);
        }

        // Step 3: Shape output to requested fields.
        // Shaping into dynamic objects only pays off when a field subset was requested;
        // otherwise the typed DTOs are returned as-is and serialize to the same camelCase
        // JSON without the per-row ExpandoObject allocation and boxing. It reflects over the runtime
        // object, so it works identically on a mapped DTO and a projected one.
        var paginationMetadata = BuildPaginationMetadata(totalItemCount, pageNumber, pageSize);

        ICollection<object> items = string.IsNullOrWhiteSpace(fields)
            ? [.. pagedDTOs.Cast<object>()]
            : [.. QueryFieldService.ShapeCollectionData(pagedDTOs, fields)];

        var paginationResult = new PagedCollectionResult<object>
        {
            Items = items,
            PaginationMetadata = paginationMetadata
        };

        return Result.Success(paginationResult);
    }

    /// <inheritdoc />
    public virtual async Task<Result<IReadOnlyCollection<BaseLookup<TIdentifierType>>>> GetAllForLookupAsync(
        string nameProperty,
        Expression<Func<TEntity, bool>>? where = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
    {
        // SECURITY (SEC-Common-24): the lookup projects the named column verbatim for every row, so
        // an existence check against the ENTITY would be enough to dump a column the DTO deliberately
        // never exposes. The allow-list is the response contract, not the entity.
        if (LookupNameContract is { } lookupContract && !lookupContract.AllowsClientKey(nameProperty))
        {
            return Result.Failure<IReadOnlyCollection<BaseLookup<TIdentifierType>>>(
            [
                Error.InvalidEntityField with
                {
                    Message = $"Lookup name property '{nameProperty}' is not part of the response contract for type '{typeof(TEntity).Name}'.",
                    Source = nameof(GetAllForLookupAsync),
                    Target = typeof(TEntity).Name
                }
            ]);
        }

        Result validateResult = QueryFieldService.Validate<TEntity>(nameProperty, allowWriteableFields: true);
        if (validateResult.IsFailure)
        {
            var errors = validateResult.Errors
                .Select(e => e with
                {
                    Source = nameof(GetAllForLookupAsync),
                    Target = typeof(TEntity).Name
                })
                .ToList();

            return Result.Failure<IReadOnlyCollection<BaseLookup<TIdentifierType>>>(errors);
        }

        return Result.Success(await Repository.GetAllForLookupAsync(
                nameProperty,
                where: where,
                asTracking: asTracking,
                cancellationToken: cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public virtual async Task<Result<TEntity>> GetEntityByIdAsync(
        string idValue,
        string? idField = null,
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        string? fields = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
    {
        // The by-id read always materializes the entity (narrowed by ApplyFieldSelection), so it is
        // the non-projected path and keeps the writable-entity-property rule.
        Result validateResult = ValidateFields(fields, projected: false);
        if (validateResult.IsFailure)
        {
            var errors = validateResult.Errors
                .Select(e => e with
                {
                    Source = nameof(GetByIdAsync),
                    Target = typeof(TEntity).Name
                })
                .ToList();

            return Result.Failure<TEntity>(errors);
        }

        // Fast path: a plain primary-key lookup skips the dynamic-filter pipeline (see
        // TryGetByIdFastPathAsync). Any other shape falls through to the full pipeline unchanged.
        Result<TEntity>? fastPath = await TryGetByIdFastPathAsync(
            idValue, idField, includeFKs, includeChildren, specification, fields, asTracking, cancellationToken)
            .ConfigureAwait(false);
        if (fastPath is not null)
            return fastPath;

        var filters = new Dictionary<string, (string Operator, string Value)>(StringComparer.OrdinalIgnoreCase)
        {
            [idField ?? IdField] = ("EQUALS", idValue)
        };

        var (entities, _) = await BuildQueryAsync(
            includeFKs: includeFKs,
            includeChildren: includeChildren,
            specification: specification,
            filters: filters,
            sortColumn: null,
            sortDirection: null,
            fields: fields,
            asTracking: asTracking,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var item = entities.FirstOrDefault();
        if (item is null)
        {
            return Result.Failure<TEntity>(
                Error.NotFound
                    .WithSource(nameof(GetByIdAsync))
                    .WithTarget(typeof(TEntity).Name));
        }

        return Result.Success(item);
    }

    /// <inheritdoc />
    public virtual async Task<Result<object>> GetByIdAsync(
        TIdentifierType id,
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        string? fields = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
    {
        var idValue = id.ToString() ?? throw new InvalidOperationException($"The identifier type '{typeof(TIdentifierType).Name}' returned null from ToString().");
        var getResult = await GetEntityByIdAsync(
            idValue: idValue,
            includeFKs: includeFKs,
            includeChildren: includeChildren,
            specification: specification,
            fields: fields,
            asTracking: asTracking,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!getResult.TryGetValue(out var found))
            return Result.Failure<object>(getResult.Errors);

        var dto = DTOMapper.MapToDTO(found);

        // Same rule as the list path: only shape when a field subset was requested.
        return string.IsNullOrWhiteSpace(fields)
            ? Result.Success<object>(dto)
            : Result.Success<object>(QueryFieldService.ShapeData(dto, fields));
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(
        Expression<Func<TEntity, bool>> where,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default)
        => Repository.ExistsAsync(where, ignoreQueryFilters, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// The sort column is validated as the list read validates it (one name, resolved through
    /// <see cref="DTOToEntityPropertyMap"/>, <see cref="FieldContract"/> and the entity's properties) and
    /// a name found in <see cref="DTOToEntityPropertyMap"/> is replaced by its entity value before the
    /// repository runs; a mapped navigation path is refused there as <c>Error.InvalidEntityField</c>.
    /// Rows are mapped with <see cref="DTOMapper"/> in repository order.
    /// </remarks>
    public virtual async Task<Result<KeysetCollectionResult<TEntityDTO>>> GetPageByCursorAsync(
        KeysetPageRequest request,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validation = QueryFieldService.ValidateSortColumn<TEntity>(request.SortColumn, PropertyMap, FieldContract);
        if (validation.IsFailure)
        {
            return Result.Failure<KeysetCollectionResult<TEntityDTO>>(
                [.. validation.Errors.Select(e => e with
                {
                    Source = nameof(GetPageByCursorAsync),
                    Target = typeof(TEntity).Name,
                })
                ]);
        }

        var entityRequest = request;
        if (!string.IsNullOrWhiteSpace(request.SortColumn)
            && PropertyMap.TryGetValue(request.SortColumn.Trim(), out var entitySortColumn))
        {
            entityRequest = request with { SortColumn = entitySortColumn };
        }

        var page = await Repository.GetPageByCursorAsync(entityRequest, specification, cancellationToken).ConfigureAwait(false);
        if (!page.TryGetValue(out var entities))
            return Result.Failure<KeysetCollectionResult<TEntityDTO>>(page.Errors);

        return Result.Success(new KeysetCollectionResult<TEntityDTO>(DTOMapper.MapToDTOs([.. entities.Items]), entities.NextCursor));
    }

    /// <inheritdoc />
    /// <remarks>
    /// One keyset read over <c>LastModifiedOn</c> ascending (<c>Id</c> as tie-break) through a
    /// specification that lifts the soft-delete filter only, so the tenant filter stays in force. A
    /// soft-deleted row is reported as a tombstone and never mapped, so none of its fields leave the
    /// service; a live row carries its <see cref="DTOMapper"/> DTO. <c>ChangedOn</c> is
    /// <c>LastModifiedOn</c>, else <c>CreatedOn</c>.
    /// </remarks>
    public virtual async Task<Result<KeysetCollectionResult<EntityChange<TEntityDTO, TIdentifierType>>>> GetChangesSinceAsync(
        DateTime? since,
        string? cursor,
        int pageSize,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        CancellationToken cancellationToken = default)
    {
        var feedSpecification = new ChangeFeedSpecification<TEntity, TIdentifierType>(ToUtc(since), specification);
        var request = new KeysetPageRequest(
            pageSize,
            nameof(AuditableBaseEntity<>.LastModifiedOn),
            descending: false,
            cursor);

        var page = await Repository.GetPageByCursorAsync(request, feedSpecification, cancellationToken).ConfigureAwait(false);
        if (!page.TryGetValue(out var entities))
            return Result.Failure<KeysetCollectionResult<EntityChange<TEntityDTO, TIdentifierType>>>(page.Errors);

        var rows = entities.Items.ToList();

        // Only live rows are mapped, in page order; the mapper returns them in the order given.
        var liveDtos = new Queue<TEntityDTO>(DTOMapper.MapToDTOs([.. rows.Where(e => !e.IsDeleted)]));

        var changes = rows
            .Select(row => new EntityChange<TEntityDTO, TIdentifierType>
            {
                Id = row.Id,
                IsDeleted = row.IsDeleted,
                ChangedOn = row.LastModifiedOn ?? row.CreatedOn,
                Item = row.IsDeleted ? default : liveDtos.Dequeue(),
            })
            .ToList();

        return Result.Success(new KeysetCollectionResult<EntityChange<TEntityDTO, TIdentifierType>>(changes, entities.NextCursor));
    }

    /// <summary>Normalizes the feed's lower bound: a local value is converted, an unspecified one is taken as UTC.</summary>
    private static DateTime? ToUtc(DateTime? since) => since switch
    {
        null => null,
        { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
        { Kind: DateTimeKind.Unspecified } unspecified => DateTime.SpecifyKind(unspecified, DateTimeKind.Utc),
        { } utc => utc,
    };

    /// <summary>
    /// Validates a client-supplied <c>fields=</c> list against what shaping will actually do with it
    /// (M227). Shaping reflects over <typeparamref name="TEntityDTO"/>, so every name must resolve
    /// through <see cref="DTOToEntityPropertyMap"/>, <see cref="FieldContract"/> and the DTO's own
    /// properties, exactly as sort and filter keys do: a DTO-only name is accepted, and an
    /// entity-only name (which has no DTO accessor and would shape every row into an empty object)
    /// is refused.
    /// </summary>
    /// <param name="fields">The comma-separated field list, or null.</param>
    /// <param name="projected">
    /// Whether the read is served by the projector. When it is not, the pipeline narrows the
    /// ENTITY with a <c>MemberInit</c> over the requested names before mapping, so each name must
    /// also be a writable entity property: a name the entity lacks or cannot set would leave the
    /// mapper reading unprojected (default) values.
    /// </param>
    /// <returns>A success result, or a failure carrying every validation error.</returns>
    private Result ValidateFields(string? fields, bool projected)
    {
        var dtoResult = QueryFieldService.Validate<TEntityDTO>(
            fields, PropertyMap, allowWriteableFields: true, FieldContract);

        return projected
            ? dtoResult
            : Result.Combine(dtoResult, QueryFieldService.Validate<TEntity>(fields, allowWriteableFields: false));
    }

    /// <summary>
    /// Whether this read can be served by the server-side projection path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three conditions. A projector must be registered at all. There must be no unsupported
    /// (cross-source) includes: those are loaded row by row after materialization by the navigation
    /// populator, which a projection has no rows to hand it. And the caller must not have asked for
    /// tracking: a projection produces DTOs, which the change tracker has nothing to do with, so
    /// honoring <c>asTracking</c> means staying on the entity path.
    /// </para>
    /// <para>
    /// Field shaping deliberately does NOT disqualify: shaping runs after materialization, over
    /// whatever object the pipeline produced, so it behaves the same on a projected DTO.
    /// </para>
    /// </remarks>
    private bool CanProject(NavigationMetadata navigationMetadata, bool asTracking)
        => DTOProjector is not null
            && !asTracking
            && navigationMetadata.UnsupportedIncludes.Count == 0;

    /// <summary>
    /// The base query of a list read and of a by-id read that carries a specification: the plain
    /// table without a specification, otherwise the repository's
    /// <see cref="IReadRepository{TEntity, TIdentifierType}.QueryFor"/> view of it.
    /// </summary>
    private IQueryable<TEntity> ListBaseQuery(ISpecification<TEntity, TIdentifierType>? specification, bool asTracking)
    {
        if (specification is null)
            return asTracking ? Repository.Table : Repository.TableNoTracking;

        // The caller asked for tracking and the specification did not: the request's choice wins,
        // carried through a tracked view of the same scope.
        return asTracking && specification is not QuerySpecification<TEntity, TIdentifierType> { AsTracking: true }
            ? Repository.QueryFor(new TrackedView(specification))
            : Repository.QueryFor(specification);
    }

    /// <summary>
    /// A tracked copy of a specification's scope (criteria, includes, soft-delete scope), for a list or
    /// by-id read whose caller asked for tracking when the specification itself did not. Ordering and
    /// paging are not copied: <see cref="IReadRepository{TEntity, TIdentifierType}.QueryFor"/> applies
    /// neither, and the default ordering is read from the original specification.
    /// </summary>
    private sealed class TrackedView : QuerySpecification<TEntity, TIdentifierType>
    {
        public TrackedView(ISpecification<TEntity, TIdentifierType> scope)
        {
            Criteria = scope.Criteria;

            if (scope is QuerySpecification<TEntity, TIdentifierType> shaped)
            {
                foreach (var path in shaped.IncludePaths)
                    AddInclude(path);

                if (shaped.IgnoreQueryFilters)
                    WithSoftDeleted();
            }

            WithTracking();
        }

        public override Expression<Func<TEntity, bool>> Criteria { get; }
    }

    /// <summary>
    /// Assembles the query parameters and delegates execution to the <see cref="IEntityQueryPipeline"/>
    /// for the by-id read. The base query is <see cref="ListBaseQuery"/>, the same one the list read
    /// starts from, so a specification scopes both reads alike (criteria, soft-delete scope, includes,
    /// tracking) and neither can drop part of it: handing the pipeline only the criteria would
    /// silently lose a <c>WithSoftDeleted()</c> scope on the by-id read alone.
    /// </summary>
    private Task<(IReadOnlyCollection<TEntity> Items, int TotalCount)> BuildQueryAsync(
        bool includeFKs,
        bool includeChildren,
        ISpecification<TEntity, TIdentifierType>? specification,
        Dictionary<string, (string Operator, string Value)>? filters,
        string? sortColumn,
        string? sortDirection,
        string? fields,
        int? pageNumber = null,
        int? pageSize = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
    {
        var baseQuery = ListBaseQuery(specification, asTracking);

        var navigationMetadata = NavigationMetadataProvider.BuildIncludes<TEntity>(includeFKs, includeChildren);

        var parameters = new EntityQueryParameters<TEntity>
        {
            Filters = filters,
            SortColumn = sortColumn,
            SortDirection = sortDirection,
            Fields = fields,
            PageNumber = pageNumber,
            PageSize = pageSize,
            IncludeFKs = includeFKs,
            IncludeChildren = includeChildren,
            DTOToEntityPropertyMap = PropertyMap,
            FieldContract = FieldContract
        };

        return QueryPipeline.ExecuteAsync<TEntity, TIdentifierType>(
            baseQuery,
            navigationMetadata,
            parameters,
            NavigationPopulator.PopulateAsync,
            cancellationToken);
    }

    /// <summary>
    /// Builds the response's pagination metadata so that every value describes what the pipeline
    /// ACTUALLY did, never what the caller asked for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both branches go through the validating constructor, which (like the init accessors) throws
    /// on a negative value, so every input is floored or clamped here before it is passed in.
    /// </para>
    /// <para>
    /// A paginated read takes its page number and page size from the same <see cref="PageWindow"/>
    /// <see cref="Query.PagingMath"/> hands the pipeline, so the metadata cannot drift from the page
    /// actually read. The window's page size stays the clamped request even when its <c>Take</c> is
    /// the 0 sentinel for an unreachable offset, so the metadata never advertises <c>PageSize = 0</c>
    /// for a request whose page size was perfectly valid.
    /// </para>
    /// </remarks>
    private static PaginationMetadata BuildPaginationMetadata(int totalItemCount, int? pageNumber, int? pageSize)
    {
        // The pipeline owns the total and should never report a negative one, but the constructor
        // throws on negatives: floor it so a bad count degrades the metadata instead of turning
        // a successful read into a 500.
        var safeTotalItemCount = Math.Max(totalItemCount, 0);

        if (!pageNumber.HasValue || !pageSize.HasValue)
        {
            // An unpaginated read still materializes at most the framework ceiling while reporting
            // the true total, so the page size is the row count actually returned, not the total.
            // An empty result leaves PageSize = 0, which the constructor accepts (it rejects only
            // negatives) and which keeps the derived values coherent: TotalPageCount, FirstRowOnPage
            // and LastRowOnPage are all 0.
            return new PaginationMetadata(
                totalItemCount: safeTotalItemCount,
                pageSize: Math.Min(safeTotalItemCount, Query.EntityQueryPipeline.MaxUnboundedResultLimit),
                currentPage: 1);
        }

        // The same window the pipeline paged with: at least one row, at most the framework ceiling,
        // and any page below 1 served as page 1. Without that floor, pageSize = 0 would advertise
        // PageSize = 0 and collapse every derived value to 0 while the pipeline had really fetched
        // one row (and a negative value would make the constructor throw).
        var window = PagingMath.Clamp(pageNumber.Value, pageSize.Value, Query.EntityQueryPipeline.MaxUnboundedResultLimit);

        return new PaginationMetadata(
            totalItemCount: safeTotalItemCount,
            pageSize: window.PageSize,
            currentPage: window.PageNumber);
    }
}
