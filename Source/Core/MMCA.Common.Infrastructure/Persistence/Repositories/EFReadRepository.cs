using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;

namespace MMCA.Common.Infrastructure.Persistence.Repositories;

/// <summary>
/// EF Core read-only repository providing query operations (get, count, exists) without mutation support.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
internal partial class EFReadRepository<TEntity, TIdentifierType>(
    DbContext context
) : IReadRepository<TEntity, TIdentifierType>
    where TEntity : AuditableBaseEntity<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>
    /// Upper bound on the lookup-selector cache. Past it the selector is built per request rather
    /// than admitted, which is correct and only slightly slower. No admission lock is taken, so
    /// concurrent misses can overshoot it slightly.
    /// </summary>
    private const int MaxLookupSelectorCacheEntries = 512;

    protected DbContext Context { get; } = context ?? throw new ArgumentNullException(nameof(context));

    /// <summary>
    /// The single global filter <c>ignoreQueryFilters: true</c> is allowed to drop. EF 10 names
    /// filters, and the framework registers two: <c>SoftDelete</c> and <c>Tenant</c>. Dropping both
    /// (EF's parameterless <c>IgnoreQueryFilters()</c>) would let a caller asking to see deleted rows
    /// silently read every tenant's data, so the repository names the one it means.
    /// </summary>
    private static readonly string[] SoftDeleteFilterOnly = [DbContexts.ApplicationDbContext.SoftDeleteFilterName];

    protected virtual DbSet<TEntity> Entities => Context.Set<TEntity>();

    /// <inheritdoc />
    public virtual async Task<IReadOnlyCollection<TEntity>> GetAllAsync(
        IEnumerable<string> includes,
        Expression<Func<TEntity, bool>>? where = null,
        Expression<Func<TEntity, string>>? orderBy = null,
        Expression<Func<TEntity, TEntity>>? select = null,
        bool asTracking = false,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default)
    {
        var query = BaseQuery(asTracking);

        if (ignoreQueryFilters)
            query = query.IgnoreQueryFilters(SoftDeleteFilterOnly);

        query = ApplyIncludes(query, includes);

        if (where is not null)
            query = query.Where(where);

        if (orderBy is not null)
            query = query.OrderBy(orderBy);

        if (select is not null)
            return await query.Select(select).ToListAsync(cancellationToken).ConfigureAwait(false);

        return await query.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyCollection<TResult>> GetProjectedAsync<TResult>(
        Expression<Func<TEntity, TResult>> select,
        Expression<Func<TEntity, bool>>? where = null,
        bool asTracking = false,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(select);

        var query = BaseQuery(asTracking);

        if (ignoreQueryFilters)
            query = query.IgnoreQueryFilters(SoftDeleteFilterOnly);

        if (where is not null)
            query = query.Where(where);

        return await query.Select(select).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual Task<TEntity?> FirstOrDefaultAsync(
        Expression<Func<TEntity, bool>> where,
        IEnumerable<string>? includes = null,
        bool asTracking = false,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(where);

        var query = BaseQuery(asTracking);

        if (ignoreQueryFilters)
            query = query.IgnoreQueryFilters(SoftDeleteFilterOnly);

        if (includes is not null)
            query = ApplyIncludes(query, includes);

        // TOP 1 at the database, not a materialized set narrowed in memory afterwards.
        return query.FirstOrDefaultAsync(where, cancellationToken);
    }

    /// <inheritdoc />
    public virtual Task<TEntity?> FirstOrDefaultAsync(
        ISpecification<TEntity, TIdentifierType> specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);

        // The full shape, ordering included: "first" is only meaningful against a defined order, and
        // the specification is where that order is declared.
        return SpecificationEvaluator
            .Apply<TEntity, TIdentifierType>(BaseQueryFor(specification), specification)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyDictionary<TKey, int>> CountByAsync<TKey>(
        Expression<Func<TEntity, TKey>> keySelector,
        Expression<Func<TEntity, bool>>? where = null,
        CancellationToken cancellationToken = default)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(keySelector);

        var query = BaseQuery(asTracking: false);

        if (where is not null)
            query = query.Where(where);

        var groups = await query
            .GroupBy(keySelector)
            .Select(group => new GroupedCount<TKey>(group.Key, group.Count()))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return groups.ToDictionary(group => group.Key, group => group.Value);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyDictionary<TKey, decimal>> SumByAsync<TKey>(
        Expression<Func<TEntity, TKey>> keySelector,
        Expression<Func<TEntity, decimal>> sumSelector,
        Expression<Func<TEntity, bool>>? where = null,
        CancellationToken cancellationToken = default)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(sumSelector);

        var query = BaseQuery(asTracking: false);

        if (where is not null)
            query = query.Where(where);

        // GroupBy with an ELEMENT selector: the summed column is chosen inside the grouping, so the
        // caller's expression tree reaches the provider intact. Summing over the grouping with a
        // separately supplied expression would need the tree spliced in by hand.
        var groups = await query
            .GroupBy(keySelector, sumSelector)
            .Select(group => new GroupedSum<TKey>(group.Key, group.Sum()))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return groups.ToDictionary(group => group.Key, group => group.Value);
    }

    /// <summary>One <c>GROUP BY</c> row of <see cref="CountByAsync{TKey}"/>.</summary>
    /// <param name="Key">The grouping key.</param>
    /// <param name="Value">The number of rows carrying that key.</param>
    private sealed record class GroupedCount<TKey>(TKey Key, int Value);

    /// <summary>One <c>GROUP BY</c> row of <see cref="SumByAsync{TKey}"/>.</summary>
    /// <param name="Key">The grouping key.</param>
    /// <param name="Value">The summed value for that key.</param>
    private sealed record class GroupedSum<TKey>(TKey Key, decimal Value);

    /// <inheritdoc />
    public virtual async Task<(IReadOnlyCollection<TEntity> Active, IReadOnlyCollection<TEntity> SoftDeleted)> FindIncludingDeletedAsync(
        Expression<Func<TEntity, bool>> where,
        IEnumerable<string>? includes = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(where);

        // One round trip with the soft-delete filter dropped, split afterwards: two queries would
        // let a concurrent delete land between them and report the same row in neither half.
        var query = BaseQuery(asTracking).IgnoreQueryFilters(SoftDeleteFilterOnly);

        if (includes is not null)
            query = ApplyIncludes(query, includes);

        var rows = await query.Where(where).ToListAsync(cancellationToken).ConfigureAwait(false);

        List<TEntity> active = [];
        List<TEntity> softDeleted = [];

        foreach (var row in rows)
        {
            (row.IsDeleted ? softDeleted : active).Add(row);
        }

        return (active, softDeleted);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyCollection<BaseLookup<TIdentifierType>>> GetAllForLookupAsync(
        string nameProperty,
        Expression<Func<TEntity, bool>>? where = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
    {
        var query = BaseQuery(asTracking);

        if (where is not null)
            query = query.Where(where);

        var selector = GetOrBuildLookupSelector(nameProperty);

        // SECURITY (SEC-Common-24): this path never enters EntityQueryPipeline, so the framework's
        // row ceiling has to be applied here or a lookup stays the one unpaginated, uncapped read in
        // the framework. Take runs BEFORE the projection is materialized, so the provider emits the
        // ceiling as a TOP/LIMIT rather than reading the table and trimming in memory. Both legs
        // below keep that ordering.
        if (selector is Expression<Func<TEntity, BaseLookup<TIdentifierType>>> stringSelector)
        {
            return await query
                .Select(stringSelector)
                .OrderBy(l => l.Name)
                .Take(EntityQueryPipeline.MaxUnboundedResultLimit)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        // A non-string name property is formatted in memory instead. ToString() has no server-side
        // translation for a value-object property (an Email, say), so appending it to the projection
        // would throw InvalidOperationException for the whole query and surface as an HTTP 500 on a
        // property QueryFieldService had already approved. The raw value comes back in its own CLR
        // type under the same server-side ceiling, which bounds what the in-memory leg touches.
        var rawNameType = selector.ReturnType.GetGenericArguments()[1];
        var pending = (Task<IReadOnlyCollection<BaseLookup<TIdentifierType>>>)ExecuteRawLookupMethod
            .MakeGenericMethod(rawNameType)
            .Invoke(null, [query, selector, cancellationToken])!;

        return await pending.ConfigureAwait(false);
    }

    /// <summary>
    /// Closed over the name property's own CLR type by <see cref="GetAllForLookupAsync"/>: the type
    /// is only known once the property has been resolved, which is after compile time.
    /// </summary>
    private static readonly MethodInfo ExecuteRawLookupMethod = typeof(EFReadRepository<TEntity, TIdentifierType>)
        .GetMethod(nameof(ExecuteRawLookupAsync), BindingFlags.Public | BindingFlags.Static)!;

    /// <summary>
    /// Runs the lookup for a non-string name property: the raw value is projected, ordered and
    /// capped server-side, then formatted to the lookup's display name in memory. Public only so the
    /// closing above needs no accessibility bypass; the declaring repository is internal.
    /// </summary>
    /// <typeparam name="TName">The name property's own CLR type.</typeparam>
    /// <param name="query">The filtered entity query.</param>
    /// <param name="selector">The projection onto <see cref="LookupRow{TId,TName}"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The capped, ordered lookups with their display names formatted.</returns>
    public static async Task<IReadOnlyCollection<BaseLookup<TIdentifierType>>> ExecuteRawLookupAsync<TName>(
        IQueryable<TEntity> query,
        Expression<Func<TEntity, LookupRow<TIdentifierType, TName>>> selector,
        CancellationToken cancellationToken)
    {
        var rows = await query
            .Select(selector)
            .OrderBy(row => row.Name)
            .Take(EntityQueryPipeline.MaxUnboundedResultLimit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return [.. rows.Select(row => new BaseLookup<TIdentifierType>
        {
            Id = row.Id,
            Name = row.Name is null ? string.Empty : row.Name.ToString() ?? string.Empty,
        })];
    }

    /// <summary>
    /// Caches the built projection expression trees per name property so repeated lookup queries
    /// avoid building the projection expression each time.
    /// Keyed by the property's CANONICAL name; safe across concurrent requests via
    /// <see cref="ConcurrentDictionary{TKey,TValue}"/>.
    /// </summary>
    /// <remarks>
    /// Canonical, not the client's spelling (SEC-Store-14). Reflection resolves a property name
    /// case-insensitively, so keyed on the client's spelling every case permutation of a real column would mint its own
    /// never-evicted entry: 2^N spellings of an N-letter name, from an anonymous endpoint. Resolving
    /// the <see cref="PropertyInfo"/> first collapses them onto one entry, and
    /// <see cref="MaxLookupSelectorCacheEntries"/> bounds what remains, like the sibling caps in
    /// <c>QueryFieldService</c> but without their admission lock, so concurrent misses can overshoot
    /// it slightly.
    /// </remarks>
    private static readonly ConcurrentDictionary<(Type EntityType, string PropertyName), LambdaExpression> LookupSelectorCache = new();

    /// <summary>
    /// Gets or builds the projection expression for the named property: straight to
    /// <see cref="BaseLookup{TIdentifierType}"/> for a string property, or to
    /// <see cref="LookupRow{TId,TName}"/> carrying the raw value for anything else.
    /// </summary>
    private static LambdaExpression GetOrBuildLookupSelector(string nameProperty)
    {
        // The canonical name is what the expression tree would have resolved to anyway, so keying on
        // it changes nothing about the built selector, only about how many copies of it exist.
        var canonicalName = typeof(TEntity)
            .GetProperty(nameProperty, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
            ?.Name ?? nameProperty;

        var key = (typeof(TEntity), canonicalName);

        if (LookupSelectorCache.TryGetValue(key, out var cached))
            return cached;

        // The Count check (which takes every bucket lock) runs only on a miss. Unlike
        // QueryFieldService no admission lock is taken, so concurrent misses can overshoot the cap
        // slightly.
        if (LookupSelectorCache.Count >= MaxLookupSelectorCacheEntries)
            return BuildLookupSelector(canonicalName);

        return LookupSelectorCache.GetOrAdd(
            key,
            static key => BuildLookupSelector(key.PropertyName));
    }

    private static LambdaExpression BuildLookupSelector(string canonicalName)
    {
        var param = Expression.Parameter(typeof(TEntity), "e");
        var idAccess = Expression.Property(param, "Id");
        var nameAccess = Expression.Property(param, canonicalName);

        if (nameAccess.Type != typeof(string))
        {
            // The raw value, in its own CLR type: EF materializes it through whatever value
            // converter the property carries, and ExecuteRawLookupAsync formats it afterwards.
            var rowType = typeof(LookupRow<,>).MakeGenericType(typeof(TIdentifierType), nameAccess.Type);
            var rowBody = Expression.MemberInit(
                Expression.New(rowType),
                Expression.Bind(rowType.GetProperty(nameof(LookupRow<,>.Id))!, idAccess),
                Expression.Bind(rowType.GetProperty(nameof(LookupRow<,>.Name))!, nameAccess));

            return Expression.Lambda(
                typeof(Func<,>).MakeGenericType(typeof(TEntity), rowType),
                rowBody,
                param);
        }

        var lookupType = typeof(BaseLookup<TIdentifierType>);
        var body = Expression.MemberInit(
            Expression.New(lookupType),
            Expression.Bind(lookupType.GetProperty(nameof(BaseLookup<>.Id))!, idAccess),
            Expression.Bind(
                lookupType.GetProperty(nameof(BaseLookup<>.Name))!,
                Expression.Coalesce(nameAccess, Expression.Constant(string.Empty))));

        return Expression.Lambda<Func<TEntity, BaseLookup<TIdentifierType>>>(body, param);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyCollection<TEntity>> GetByIdsAsync(
        IEnumerable<TIdentifierType> ids,
        IEnumerable<string>? includes = null,
        bool asTracking = false,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);

        var idList = ids as IReadOnlyCollection<TIdentifierType> ?? [.. ids];
        if (idList.Count == 0)
            return [];

        var query = BaseQuery(asTracking);

        if (ignoreQueryFilters)
            query = query.IgnoreQueryFilters(SoftDeleteFilterOnly);

        if (includes is not null)
            query = ApplyIncludes(query, includes);

        return await query.Where(e => idList.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual Task<TEntity?> GetByIdAsync(
        TIdentifierType id,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);

        // A filtered query, not FindAsync: FindAsync serves a tracked instance straight from the
        // identity map without evaluating the global soft-delete filter, so an entity soft-deleted
        // earlier in the same scope would come back as if it were live. Table (tracked) is deliberate:
        // EFRepository inherits this member and write handlers load through it (the generic delete
        // handler when it declares no includes, the user-account handlers, and the
        // AuthenticationServiceBase and UserAdministrationServiceBase workflows), mutate, and save, so
        // a no-tracking query would turn those into silent no-ops.
        return Table.FirstOrDefaultAsync(e => e.Id.Equals(id), cancellationToken);
    }

    /// <inheritdoc />
    public virtual Task<TEntity?> GetByIdAsync(
        TIdentifierType id,
        IEnumerable<string> includes,
        bool asTracking = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(includes);

        var query = BaseQuery(asTracking);
        query = ApplyIncludes(query, includes);

        return query.FirstOrDefaultAsync(e => e.Id.Equals(id), cancellationToken);
    }

    /// <inheritdoc />
    public virtual Task<int> CountAsync(CancellationToken cancellationToken = default)
        => Entities.CountAsync(cancellationToken);

    /// <inheritdoc />
    public virtual Task<int> CountAsync(
        Expression<Func<TEntity, bool>> where,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(where);

        return Entities.CountAsync(where, cancellationToken);
    }

    /// <inheritdoc />
    public virtual Task<int> CountAsync(
        ISpecification<TEntity, TIdentifierType> specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);

        return SpecificationEvaluator
            .Apply<TEntity, TIdentifierType>(BaseQueryFor(specification), specification, applyShape: false)
            .CountAsync(cancellationToken);
    }

    /// <summary>
    /// Checks whether an entity with the given ID exists.
    /// </summary>
    public virtual Task<bool> ExistsAsync(
        TIdentifierType id,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);

        return AnyAsync(
            ignoreQueryFilters ? Entities.IgnoreQueryFilters(SoftDeleteFilterOnly) : Entities,
            e => e.Id.Equals(id),
            cancellationToken);
    }

    /// <inheritdoc />
    public virtual Task<bool> ExistsAsync(
        Expression<Func<TEntity, bool>> where,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(where);

        return AnyAsync(
            ignoreQueryFilters ? Entities.IgnoreQueryFilters(SoftDeleteFilterOnly) : Entities,
            where,
            cancellationToken);
    }

    /// <summary>
    /// Existence check, engine-aware.
    /// </summary>
    /// <remarks>
    /// The non-relational engine (Cosmos DB) needs <c>CountAsync</c>: its provider generates invalid
    /// SQL (unresolved 'root' identifier) when translating a predicated <c>AnyAsync</c> into a
    /// subquery. Every relational engine gets <c>AnyAsync</c>, which short-circuits at the first
    /// match; <c>CountAsync</c> reads every matching row, so on a predicate that matches a wide set
    /// the workaround would cost O(matches) on engines that never needed it.
    /// </remarks>
    private async Task<bool> AnyAsync(
        IQueryable<TEntity> query,
        Expression<Func<TEntity, bool>> where,
        CancellationToken cancellationToken)
        => TranslatesAny
            ? await query.AnyAsync(where, cancellationToken).ConfigureAwait(false)
            : await query.CountAsync(where, cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>
    /// Gets the capabilities of the engine behind the context, or <see langword="null"/> for a plain
    /// <see cref="DbContext"/> that is not a framework context (a directly-constructed test double),
    /// which is read as a relational engine that sorts nulls first.
    /// </summary>
    private protected DataSourceEngineCapabilities? EngineCapabilities =>
        (Context as DbContexts.ApplicationDbContext)?.Engine.Capabilities;

    /// <summary>Gets a value indicating whether the engine's LINQ provider translates a predicated <c>Any</c>.</summary>
    private bool TranslatesAny => EngineCapabilities?.IsRelational ?? true;

    /// <summary>
    /// Gets a value indicating whether the engine sorts nulls first ascending (SQL Server, SQLite);
    /// PostgreSQL sorts them last.
    /// </summary>
    private bool NullsSortFirstAscending => EngineCapabilities?.NullsSortFirstAscending ?? true;

    /// <summary>Gets a tracked queryable over the entity set.</summary>
    public virtual IQueryable<TEntity> Table => Entities;

    /// <summary>Gets a no-tracking queryable — use for read-only queries to avoid change-tracker overhead.</summary>
    public virtual IQueryable<TEntity> TableNoTracking => Entities.AsNoTracking();

    /// <summary>Gets a no-tracking queryable that loads all includes in a single SQL query.</summary>
    public virtual IQueryable<TEntity> TableNoTrackingSingleQuery => TableNoTracking.AsSingleQuery();

    /// <summary>Gets a no-tracking queryable that loads includes via separate SQL queries to avoid cartesian explosion.</summary>
    public virtual IQueryable<TEntity> TableNoTrackingSplitQuery => TableNoTracking.AsSplitQuery();

    /// <summary>
    /// The base queryable most specification-less reads start from, carrying the ambient use-case
    /// query tag (<see cref="QueryTagScope"/>). <c>CountAsync</c>, <c>ExistsAsync</c> and
    /// <c>GetByIdAsync(id)</c> query <c>Entities</c> or <c>Table</c> directly and are untagged; so is
    /// <c>AnyAsync(specification)</c>. The specification path is tagged inside
    /// <see cref="SpecificationEvaluator"/> instead, where the specification's own name is known, so
    /// no query is tagged twice for the same reason.
    /// <para>
    /// <c>Table</c> and <c>TableNoTracking</c> deliberately stay untagged: they are the public,
    /// overridable extension point a consumer composes its own queries on, and a tag belongs to the
    /// statement a repository method actually issues.
    /// </para>
    /// </summary>
    /// <param name="asTracking">Whether the caller asked for a tracked query.</param>
    /// <returns>The tagged base queryable.</returns>
    private IQueryable<TEntity> BaseQuery(bool asTracking)
        => QueryTags.Tag(asTracking ? Table : TableNoTracking, detail: null);

    /// <summary>
    /// Applies string-based eager loading includes to the query, including the collection-navigation
    /// split-query auto-switch. The logic itself lives once in
    /// <see cref="SpecificationEvaluator"/>, which the specification path uses as well, so the two
    /// entry points can never drift apart.
    /// </summary>
    /// <param name="query">The queryable to apply the includes to.</param>
    /// <param name="includes">The dot-separated navigation paths.</param>
    /// <returns>The queryable with the includes applied.</returns>
    protected static IQueryable<TEntity> ApplyIncludes(
        IQueryable<TEntity> query,
        IEnumerable<string> includes)
        => SpecificationEvaluator.ApplyIncludes(query, includes);

    // ── Specification-driven reads ───────────────────────────────────────────────────────────

    /// <summary>
    /// Chooses the base queryable a specification runs on: tracked or not, with or without the named
    /// soft-delete filter dropped. Only a
    /// <see cref="QuerySpecification{TEntity, TIdentifierType}"/> carries those choices; a plain
    /// specification gets the untracked, filtered default.
    /// </summary>
    private IQueryable<TEntity> BaseQueryFor(ISpecification<TEntity, TIdentifierType> specification)
    {
        var querySpecification = specification as QuerySpecification<TEntity, TIdentifierType>;

        var query = querySpecification?.AsTracking == true ? Table : TableNoTracking;

        return querySpecification?.IgnoreQueryFilters == true
            ? query.IgnoreQueryFilters(SoftDeleteFilterOnly)
            : query;
    }

    /// <inheritdoc />
    public virtual IQueryable<TEntity> QueryFor(ISpecification<TEntity, TIdentifierType> specification)
    {
        ArgumentNullException.ThrowIfNull(specification);

        // Criteria (and the query tag) without the shape, then the includes on their own: ordering
        // and Skip/Take belong to the caller composing on top.
        var query = SpecificationEvaluator.Apply<TEntity, TIdentifierType>(BaseQueryFor(specification), specification, applyShape: false);

        return specification is QuerySpecification<TEntity, TIdentifierType> querySpecification
            ? ApplyIncludes(query, querySpecification.IncludePaths)
            : query;
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyCollection<TEntity>> ListAsync(
        ISpecification<TEntity, TIdentifierType> specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);

        return await SpecificationEvaluator
            .Apply<TEntity, TIdentifierType>(BaseQueryFor(specification), specification)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyCollection<TResult>> ListAsync<TResult>(
        ISpecification<TEntity, TIdentifierType> specification,
        Expression<Func<TEntity, TResult>> select,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);
        ArgumentNullException.ThrowIfNull(select);

        // Select last: ordering and paging must run over entity rows, so a paged specification pages
        // the rows it means to page and only that page is projected.
        return await SpecificationEvaluator
            .Apply<TEntity, TIdentifierType>(BaseQueryFor(specification), specification)
            .Select(select)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual Task<bool> AnyAsync(
        ISpecification<TEntity, TIdentifierType> specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);

        // Criteria only, and through the same Cosmos-aware existence check the predicate overloads use.
        return AnyAsync(
            BaseQueryFor(specification),
            specification.Criteria,
            cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<Result<KeysetCollectionResult<TEntity>>> GetPageByCursorAsync(
        KeysetPageRequest request,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!KeysetQueryBuilder.TryResolveSortProperty<TEntity>(request.SortColumn, out var sortProperty))
        {
            return Result.Failure<KeysetCollectionResult<TEntity>>(
                Error.InvalidEntityField with
                {
                    Message = $"Sort column '{request.SortColumn}' does not exist on type '{typeof(TEntity).Name}'.",
                    Source = nameof(GetPageByCursorAsync),
                    Target = typeof(TEntity).Name,
                });
        }

        // Scope, then filter, then seek and take: the filters narrow the set before the page is cut.
        if (!TryFilterKeysetQuery(request, specification, out var query, out var filterErrors))
            return Result.Failure<KeysetCollectionResult<TEntity>>(filterErrors);

        if (request.Cursor is not null)
        {
            if (!TryBuildSeekPredicate(request, sortProperty, out var seek))
            {
                return Result.Failure<KeysetCollectionResult<TEntity>>(
                    Error.Validation(
                        "Error.InvalidCursor",
                        "The supplied pagination cursor isn't valid.",
                        nameof(GetPageByCursorAsync),
                        typeof(TEntity).Name));
            }

            query = query.Where(seek);
        }

        query = KeysetQueryBuilder.ApplyOrdering<TEntity, TIdentifierType>(query, sortProperty, request.Descending);

        // One extra row is the next-page probe: it is never returned, it only says whether a next
        // page exists, which is cheaper and more honest than a COUNT over the whole set.
        var rows = await query.Take(request.PageSize + 1).ToListAsync(cancellationToken).ConfigureAwait(false);

        var hasMore = rows.Count > request.PageSize;
        if (hasMore)
            rows.RemoveAt(rows.Count - 1);

        string? nextCursor = null;
        if (hasMore && rows.Count != 0)
        {
            var last = rows[^1];
            nextCursor = KeysetCursor.Encode(
                KeysetQueryBuilder.ToInvariantString(sortProperty?.GetValue(last)),
                KeysetQueryBuilder.ToInvariantString(last.Id) ?? string.Empty);
        }

        return Result.Success(new KeysetCollectionResult<TEntity>(rows, nextCursor));
    }

    /// <summary>
    /// Decodes the request's cursor and turns it into the seek predicate, or reports that the cursor
    /// is malformed (bad encoding, wrong version, or values that do not parse as this entity's key
    /// and sort types).
    /// </summary>
    private bool TryBuildSeekPredicate(
        KeysetPageRequest request,
        PropertyInfo? sortProperty,
        out Expression<Func<TEntity, bool>> seek)
    {
        seek = null!;

        if (!KeysetCursor.TryDecode(request.Cursor, out var sortText, out var idText))
            return false;

        if (!KeysetQueryBuilder.TryFromInvariantString(typeof(TIdentifierType), idText, out var id)
            || id is not TIdentifierType typedId)
        {
            return false;
        }

        object? sortValue = null;
        if (sortProperty is not null
            && sortText is not null
            && !KeysetQueryBuilder.TryFromInvariantString(sortProperty.PropertyType, sortText, out sortValue))
        {
            return false;
        }

        seek = KeysetQueryBuilder.BuildSeekPredicate<TEntity, TIdentifierType>(
            sortProperty, sortValue, typedId, request.Descending, nullsSortFirstAscending: NullsSortFirstAscending);

        return true;
    }
}

/// <summary>
/// The intermediate row a non-string lookup projection materializes: the identifier plus the name
/// property in its own CLR type. EF can translate this projection for any mapped property, while
/// appending <c>ToString()</c> to the projection cannot be translated for a value object, so the
/// display string is built from <see cref="Name"/> after materialization.
/// </summary>
/// <typeparam name="TId">The entity identifier type.</typeparam>
/// <typeparam name="TName">The name property's own CLR type.</typeparam>
internal sealed class LookupRow<TId, TName>
{
    /// <summary>Gets or sets the entity identifier.</summary>
    public TId Id { get; set; } = default!;

    /// <summary>Gets or sets the raw name value, exactly as the provider materialized it.</summary>
    public TName? Name { get; set; }
}
