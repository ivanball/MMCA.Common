using System.Collections.Concurrent;
using System.Dynamic;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Services.Query;

/// <summary>
/// Provides field validation, data shaping (field projection on DTOs), dynamic sorting,
/// and server-side field selection (builds <c>Select</c> expressions for EF Core).
/// Caches reflected property metadata per type to avoid repeated reflection.
/// </summary>
public sealed class QueryFieldService
{
    /// <summary>
    /// Upper bound on the number of entries admitted to EACH of the two field-set caches
    /// (<see cref="ProjectionCache"/> and <see cref="ShapedAccessorCache"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both caches are keyed by (entity type, normalized field set), and the field set arrives
    /// verbatim from the client's <c>fields=</c> query string: an entity with N properties has up to
    /// 2^N distinct subsets, so a caller can grow either dictionary without bound simply by
    /// permuting the list. Unlike the type-keyed caches in this class, the key space is not bounded
    /// by the number of entity types in the application.
    /// </para>
    /// <para>
    /// There is deliberately no LRU or eviction policy. These caches exist to skip repeated work for
    /// the small, hot set of field lists a real client sends, which is admitted long before the cap
    /// is reached. Past the cap each cache simply stops admitting entries and the request falls back
    /// to the uncached path (server-side projection is skipped, shaping accessors are filtered per
    /// request), which is correct but slightly slower, rather than paying for eviction bookkeeping
    /// on every lookup.
    /// </para>
    /// </remarks>
    private const int MaxCacheEntries = 512;

    /// <summary>
    /// Serializes admission to the two field-set caches, so the count check and the add are one step
    /// and <see cref="MaxCacheEntries"/> is an exact bound under concurrency. Taken on a cache miss
    /// only; a hit stays a lock-free read.
    /// </summary>
    private static readonly Lock CacheAdmissionLock = new();

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertiesCache = new();
    private static readonly ConcurrentDictionary<Type, PropertyAccessor[]> AccessorCache = new();
    private static readonly JsonNamingPolicy CamelCase = JsonNamingPolicy.CamelCase;

    /// <summary>Pre-compiled property getter with camelCase name, replacing <c>PropertyInfo.GetValue()</c> in hot paths.</summary>
    private readonly record struct PropertyAccessor(string PropertyName, string CamelCaseName, Func<object, object?> GetValue);

    private static PropertyAccessor[] GetAccessors<TEntity>()
        => AccessorCache.GetOrAdd(typeof(TEntity), static t =>
        {
            var properties = PropertiesCache.GetOrAdd(t, static tt => tt.GetProperties(BindingFlags.Public | BindingFlags.Instance));
            var accessors = new PropertyAccessor[properties.Length];
            for (var i = 0; i < properties.Length; i++)
            {
                var prop = properties[i];
                var param = Expression.Parameter(typeof(object), "obj");
                var castObj = Expression.Convert(param, t);
                var access = Expression.Property(castObj, prop);
                var boxed = Expression.Convert(access, typeof(object));
                var getter = Expression.Lambda<Func<object, object?>>(boxed, param).Compile();
                accessors[i] = new PropertyAccessor(prop.Name, CamelCase.ConvertName(prop.Name), getter);
            }

            return accessors;
        });

    /// <summary>
    /// Shapes a single entity into an <see cref="ExpandoObject"/> containing only the requested fields.
    /// If <paramref name="fields"/> is null or empty, all properties are included.
    /// </summary>
    /// <typeparam name="TEntity">The entity/DTO type.</typeparam>
    /// <param name="entity">The entity to shape.</param>
    /// <param name="fields">Comma-separated field names, or null for all fields.</param>
    /// <returns>A dynamic object containing the selected properties.</returns>
    public static ExpandoObject ShapeData<TEntity>(TEntity entity, string? fields)
    {
        var accessors = GetShapedAccessors<TEntity>(fields);

        IDictionary<string, object?> shapedObject = new ExpandoObject();

        foreach (var accessor in accessors)
        {
            shapedObject[accessor.CamelCaseName] = accessor.GetValue(entity!);
        }

        return (ExpandoObject)shapedObject;
    }

    /// <summary>
    /// Shapes a collection of entities into <see cref="ExpandoObject"/> instances containing only the requested fields.
    /// </summary>
    /// <typeparam name="TEntity">The entity/DTO type.</typeparam>
    /// <param name="entities">The entities to shape.</param>
    /// <param name="fields">Comma-separated field names, or null for all fields.</param>
    /// <returns>A list of dynamic objects containing the selected properties.</returns>
    public static List<ExpandoObject> ShapeCollectionData<TEntity>(
        IEnumerable<TEntity> entities,
        string? fields)
    {
        var accessors = GetShapedAccessors<TEntity>(fields);

        List<ExpandoObject> shapedObjects = [];

        foreach (TEntity entity in entities)
        {
            IDictionary<string, object?> shapedObject = new ExpandoObject();

            foreach (var accessor in accessors)
            {
                shapedObject[accessor.CamelCaseName] = accessor.GetValue(entity!);
            }

            shapedObjects.Add((ExpandoObject)shapedObject);
        }

        return shapedObjects;
    }

    /// <summary>
    /// Applies dynamic sorting via LINQ Dynamic. Resolves DTO property names through
    /// <paramref name="dtoToEntityPropertyMap"/> before building the sort expression.
    /// A sort column with no map entry is accepted only when it names a real public property
    /// of <typeparamref name="TEntity"/> (the same contract filter validation applies);
    /// anything else falls back to <paramref name="defaultSort"/> instead of reaching Dynamic
    /// LINQ, so a client-supplied string can never order by nested paths or expressions the
    /// DTO does not expose (hidden-column data inference, unindexed-sort load, parse-error 500s).
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="query">The queryable to sort.</param>
    /// <param name="sortColumn">The property name to sort by.</param>
    /// <param name="sortDirection">"asc" or "desc".</param>
    /// <param name="dtoToEntityPropertyMap">DTO-to-entity property name mapping (server-authored; entries may be navigation paths or expressions).</param>
    /// <param name="defaultSort">Fallback sort expression when no valid sort column is specified.</param>
    /// <param name="tieBreakProperty">
    /// Optional server-supplied property name appended as a final ascending key, making the order
    /// total. Pass it whenever the caller pages: see the remarks.
    /// </param>
    /// <returns>The sorted queryable.</returns>
    /// <remarks>
    /// <para>
    /// <b>Why the tie-break matters.</b> <c>Skip</c>/<c>Take</c> over a query whose ORDER BY is not
    /// total is undefined: rows sharing the sort value may come back in any order, and the database
    /// is free to choose a different one per statement. The same row could then appear on two
    /// consecutive pages while another appeared on neither, from data that never changed. Sorting on
    /// a non-unique column (a status, a name) makes that the common case rather than the corner
    /// case, and paging with NO sort column at all leaves the entire order undefined.
    /// </para>
    /// <para>
    /// Passing the entity's key as <paramref name="tieBreakProperty"/> fixes both shapes: it is
    /// appended after the requested sort, or used alone when no valid sort column was given. The
    /// value is server-supplied (the pipeline passes <c>"Id"</c>), never client input, so it does not
    /// widen what a caller can order by.
    /// </para>
    /// </remarks>
    public static IQueryable<TEntity> ApplySorting<TEntity>(
        IQueryable<TEntity> query,
        string? sortColumn,
        string? sortDirection,
        IReadOnlyDictionary<string, string> dtoToEntityPropertyMap,
        Expression<Func<TEntity, object>>? defaultSort = null,
        string? tieBreakProperty = null)
        => ApplySorting(query, sortColumn, sortDirection, dtoToEntityPropertyMap, fieldContract: null, defaultSort, tieBreakProperty);

    /// <summary>
    /// Applies dynamic sorting, resolving a client-supplied column against
    /// <paramref name="fieldContract"/> when the server-authored map does not cover it
    /// (SEC-ADC-09). A column the contract does not declare falls back to
    /// <paramref name="defaultSort"/> instead of ordering the page by a column the response never
    /// carries.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="query">The queryable to sort.</param>
    /// <param name="sortColumn">The property name to sort by.</param>
    /// <param name="sortDirection">"asc" or "desc".</param>
    /// <param name="dtoToEntityPropertyMap">DTO-to-entity property name mapping (server-authored; entries may be navigation paths or expressions).</param>
    /// <param name="fieldContract">
    /// The response contract; <see langword="null"/> keeps the historical entity-reflection
    /// behaviour, which is only correct for a caller whose sort columns are server-authored.
    /// </param>
    /// <param name="defaultSort">Fallback sort expression when no valid sort column is specified.</param>
    /// <param name="tieBreakProperty">Server-supplied final ascending key; see the other overload.</param>
    /// <returns>The sorted queryable.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "Grandfathered public overload released after the v1.152 baseline while RS0026/RS0027 were off; changing its signature is a breaking change (RS0026/RS0027 baseline)")]
    public static IQueryable<TEntity> ApplySorting<TEntity>(
        IQueryable<TEntity> query,
        string? sortColumn,
        string? sortDirection,
        IReadOnlyDictionary<string, string> dtoToEntityPropertyMap,
        Query.QueryFieldContract? fieldContract,
        Expression<Func<TEntity, object>>? defaultSort = null,
        string? tieBreakProperty = null)
    {
        var sortExpr = ResolveSortExpression<TEntity>(sortColumn, dtoToEntityPropertyMap, fieldContract);

        if (sortExpr is not null)
        {
            return query.OrderBy(
                Filtering.DynamicQueryConfig.Parameterized,
                BuildOrdering(sortExpr, sortDirection, tieBreakProperty));
        }

        if (defaultSort is not null)
        {
            var ordered = query.OrderBy(defaultSort);
            return string.IsNullOrWhiteSpace(tieBreakProperty)
                ? ordered
                : ordered.ThenBy(Filtering.DynamicQueryConfig.Parameterized, $"{tieBreakProperty} ascending");
        }

        return string.IsNullOrWhiteSpace(tieBreakProperty)
            ? query
            : query.OrderBy(Filtering.DynamicQueryConfig.Parameterized, $"{tieBreakProperty} ascending");
    }

    /// <summary>
    /// The list read's sort: the request's sort column when it resolves, otherwise
    /// <paramref name="defaultOrdering"/> (a specification's ordering, server-authored), otherwise
    /// the tie-break alone. The request always wins, so a specification's ordering is a default and
    /// never a second sort key layered under the client's.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="query">The queryable to sort.</param>
    /// <param name="sortColumn">The client's sort column, or null.</param>
    /// <param name="sortDirection">"asc" or "desc".</param>
    /// <param name="dtoToEntityPropertyMap">DTO-to-entity property name mapping.</param>
    /// <param name="fieldContract">The response contract, or null.</param>
    /// <param name="defaultOrdering">The ordering used when the request gives none, or null.</param>
    /// <param name="tieBreakProperty">Server-supplied final ascending key for a paginated read, or null.</param>
    /// <returns>The sorted queryable.</returns>
    internal static IQueryable<TEntity> ApplyListSorting<TEntity>(
        IQueryable<TEntity> query,
        string? sortColumn,
        string? sortDirection,
        IReadOnlyDictionary<string, string> dtoToEntityPropertyMap,
        Query.QueryFieldContract? fieldContract,
        IReadOnlyList<Domain.Specifications.OrderExpression>? defaultOrdering,
        string? tieBreakProperty)
    {
        if (defaultOrdering is not { Count: > 0 }
            || ResolveSortExpression<TEntity>(sortColumn, dtoToEntityPropertyMap, fieldContract) is not null)
        {
            return ApplySorting(query, sortColumn, sortDirection, dtoToEntityPropertyMap, fieldContract, defaultSort: null, tieBreakProperty);
        }

        for (var i = 0; i < defaultOrdering.Count; i++)
            query = ApplyOrderingStep(query, defaultOrdering[i].KeySelector, defaultOrdering[i].Descending, isFirst: i == 0);

        // The tie-break only when the default ordering does not already sort by that key: repeating a
        // column in an ORDER BY is redundant, and SQL Server rejects it outright.
        if (string.IsNullOrWhiteSpace(tieBreakProperty)
            || defaultOrdering.Any(o => IsMemberOfParameter(o.KeySelector, tieBreakProperty)))
        {
            return query;
        }

        var parameter = Expression.Parameter(typeof(TEntity), "e");
        var tieBreak = Expression.Lambda(Expression.Property(parameter, tieBreakProperty), parameter);
        return ApplyOrderingStep(query, tieBreak, descending: false, isFirst: false);
    }

    /// <summary>Whether a key selector is the bare member <paramref name="memberName"/> of its parameter (a boxing convert aside).</summary>
    private static bool IsMemberOfParameter(LambdaExpression keySelector, string memberName)
    {
        var body = keySelector.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : keySelector.Body;

        return body is MemberExpression { Expression: ParameterExpression } member
            && string.Equals(member.Member.Name, memberName, StringComparison.Ordinal);
    }

    /// <summary>
    /// Applies one typed ordering step from an untyped key selector, binding it back to its concrete
    /// key type: the first key is <c>OrderBy</c>/<c>OrderByDescending</c>, later keys
    /// <c>ThenBy</c>/<c>ThenByDescending</c>.
    /// </summary>
    private static IQueryable<TEntity> ApplyOrderingStep<TEntity>(
        IQueryable<TEntity> query,
        LambdaExpression keySelector,
        bool descending,
        bool isFirst)
    {
        var name = (isFirst, descending) switch
        {
            (true, false) => nameof(Queryable.OrderBy),
            (true, true) => nameof(Queryable.OrderByDescending),
            (false, false) => nameof(Queryable.ThenBy),
            (false, true) => nameof(Queryable.ThenByDescending),
        };

        var method = OrderingMethods[name].MakeGenericMethod(typeof(TEntity), keySelector.ReturnType);
        return (IQueryable<TEntity>)method.Invoke(null, [query, keySelector])!;
    }

    /// <summary>The four two-argument <see cref="Queryable"/> ordering methods, resolved once.</summary>
    private static readonly Dictionary<string, MethodInfo> OrderingMethods =
        new[]
        {
            nameof(Queryable.OrderBy),
            nameof(Queryable.OrderByDescending),
            nameof(Queryable.ThenBy),
            nameof(Queryable.ThenByDescending),
        }.ToDictionary(
            name => name,
            name => typeof(Queryable)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => string.Equals(m.Name, name, StringComparison.Ordinal)
                    && m.GetGenericArguments().Length == 2
                    && m.GetParameters().Length == 2),
            StringComparer.Ordinal);

    /// <summary>
    /// Resolves a client-supplied sort column to the expression Dynamic LINQ will parse: the
    /// server-authored map entry when there is one, otherwise the name of a real public property of
    /// the entity, otherwise <see langword="null"/> (the caller falls back).
    /// </summary>
    /// <remarks>
    /// With a <paramref name="fieldContract"/> the unmapped branch is gated on the RESPONSE
    /// contract before the entity is reflected over (SEC-ADC-09): a column the DTO does not declare
    /// falls back to the default sort instead of ordering the page by a column the caller cannot
    /// see. Whatever the source, the resolved path is refused past
    /// <see cref="Query.QueryFieldContract.MaxNavigationDepth"/> segments (SEC-Store-13).
    /// </remarks>
    private static string? ResolveSortExpression<TEntity>(
        string? sortColumn,
        IReadOnlyDictionary<string, string> dtoToEntityPropertyMap,
        Query.QueryFieldContract? fieldContract)
    {
        if (string.IsNullOrWhiteSpace(sortColumn))
            return null;

        // Validation trims (ValidateSortColumn), so application must too: otherwise a padded name
        // passes validation and is then silently ignored here.
        sortColumn = sortColumn.Trim();

        string? resolved;
        if (dtoToEntityPropertyMap.TryGetValue(sortColumn, out var mapped))
        {
            resolved = mapped;
        }
        else if (fieldContract is not null && !fieldContract.AllowsClientKey(sortColumn))
        {
            return null;
        }
        else
        {
            resolved = typeof(TEntity).GetProperty(
                sortColumn,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.Name;
        }

        return Query.QueryFieldContract.IsWithinNavigationDepth(resolved) ? resolved : null;
    }

    /// <summary>
    /// Builds the Dynamic LINQ ordering clause, appending the tie-break key unless the caller
    /// already sorted by that very column (repeating a key in an ORDER BY is redundant, and some
    /// providers reject it outright).
    /// </summary>
    private static string BuildOrdering(string sortExpr, string? sortDirection, string? tieBreakProperty)
    {
        var descending = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);
        var ordering = $"{sortExpr} {(descending ? "descending" : "ascending")}";

        return string.IsNullOrWhiteSpace(tieBreakProperty)
            || string.Equals(sortExpr, tieBreakProperty, StringComparison.OrdinalIgnoreCase)
                ? ordering
                : $"{ordering}, {tieBreakProperty} ascending";
    }

    /// <summary>
    /// Builds a <c>MemberInit</c> expression to project only the requested fields server-side,
    /// reducing data transferred from the database. Only writable properties can be projected
    /// (read-only/computed properties would fail EF Core translation).
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="query">The queryable to apply field selection to.</param>
    /// <param name="fields">Comma-separated field names, or null to skip projection.</param>
    /// <returns>The queryable with field selection applied.</returns>
    public static IQueryable<TEntity> ApplyFieldSelection<TEntity>(
        IQueryable<TEntity> query,
        string? fields)
    {
        if (string.IsNullOrWhiteSpace(fields))
            return query;

        var fieldsSet = ParseFields(fields);
        var key = (typeof(TEntity), NormalizeFieldsKey(fieldsSet));

        // The hit path stays a lock-free TryGetValue; the Count check (which takes every bucket lock
        // on a ConcurrentDictionary) runs only on a miss.
        if (!ProjectionCache.TryGetValue(key, out var selectExpression))
        {
            // Past the cap, skip server-side projection instead of admitting another client-shaped
            // key. Compiling the MemberInit tree per request on this path would turn cache pressure
            // into CPU churn, which is the more expensive failure; skipping projection only widens
            // the column list sent to the database, and the response shape is unchanged because
            // ShapeCollectionData still trims the payload to the requested fields.
            // At the cap nothing is admitted, so there is nothing to serialize: answer without the lock.
            if (ProjectionCache.Count >= MaxCacheEntries)
                return query;

            lock (CacheAdmissionLock)
            {
                if (!ProjectionCache.TryGetValue(key, out selectExpression))
                {
                    if (ProjectionCache.Count >= MaxCacheEntries)
                        return query;

                    selectExpression = ProjectionCache.GetOrAdd(
                        key,
                        static (_, set) => BuildProjection<TEntity>(set),
                        fieldsSet);
                }
            }
        }

        return selectExpression is null
            ? query
            : query.Select((Expression<Func<TEntity, TEntity>>)selectExpression);
    }

    /// <summary>
    /// Compiled projection lambdas, keyed by entity type and normalized field set.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Rebuilding the <c>MemberInit</c> tree per request would mean reflecting over the entity's
    /// properties and allocating a binding array on every field-projected read, unlike the sibling
    /// lookup-selector cache in <c>EFReadRepository</c>. A <see langword="null"/> value is cached
    /// deliberately: it records "this field set projects nothing writable", so the miss is not
    /// recomputed on every subsequent request.
    /// </para>
    /// <para>
    /// Capped at <see cref="MaxCacheEntries"/> (512) entries, with no LRU by design: the field-set
    /// half of the key is client-supplied, so an entity with N properties admits up to 2^N distinct
    /// keys. Past the cap, <see cref="ApplyFieldSelection"/> skips server-side projection rather
    /// than growing this dictionary further. See <see cref="MaxCacheEntries"/>.
    /// </para>
    /// </remarks>
    private static readonly ConcurrentDictionary<(Type EntityType, string Fields), LambdaExpression?> ProjectionCache = new();

    private static Expression<Func<TEntity, TEntity>>? BuildProjection<TEntity>(HashSet<string> fieldsSet)
    {
        PropertyInfo[] selectedProperties =
        [
            .. GetProperties<TEntity>()
                .Where(p => p.CanWrite && fieldsSet.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
        ];

        if (selectedProperties.Length == 0)
            return null;

        ParameterExpression parameter = Expression.Parameter(typeof(TEntity), "e");

        MemberBinding[] bindings =
        [
            .. selectedProperties
                .Select(p => Expression.Bind(p, Expression.Property(parameter, p)))
        ];

        NewExpression newExpression = Expression.New(typeof(TEntity));
        MemberInitExpression body = Expression.MemberInit(newExpression, bindings);
        return Expression.Lambda<Func<TEntity, TEntity>>(body, parameter);
    }

    /// <summary>
    /// Validates that all requested field names exist on the entity type.
    /// When <paramref name="allowWriteableFields"/> is false, read-only properties are rejected
    /// (they cannot be used for data shaping since the projection MemberInit requires setters).
    /// Consults no DTO-to-entity mapping: use the overload that takes one when the same name is
    /// later resolved through a map.
    /// </summary>
    /// <typeparam name="TEntity">The entity type to validate fields against.</typeparam>
    /// <param name="fields">Comma-separated field names to validate.</param>
    /// <param name="allowWriteableFields">If false, rejects read-only properties.</param>
    /// <returns>A success result, or a failure with validation errors.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads", Justification = "Grandfathered public overload shipped before v1.152 (RS0026/RS0027 baseline)")]
    public static Result Validate<TEntity>(string? fields, bool allowWriteableFields = false)
        => ValidateFields<TEntity>(fields, dtoToEntityPropertyMap: null, allowWriteableFields);

    /// <summary>
    /// Validates requested field names against <typeparamref name="TEntity"/>, resolving DTO-facing
    /// names through <paramref name="dtoToEntityPropertyMap"/> first. Use this overload wherever the
    /// name is later resolved through the same map (sorting and filtering both do), so validation
    /// accepts exactly what resolution accepts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A map hit is accepted UNCONDITIONALLY: the mapped value is never resolved or reflected over.
    /// Map entries are server-authored (a subclass of the query service supplies them, never the
    /// client) and their values are deliberately not plain property names of
    /// <typeparamref name="TEntity"/>: they may be nested navigation paths such as
    /// <c>"Category.Name"</c> or Dynamic LINQ expressions. Reflecting over them would reject exactly
    /// the DTO names the map exists to enable, failing validation on a mapped sort column that
    /// <c>ApplySorting</c> sorts by happily.
    /// </para>
    /// <para>
    /// A name with NO map entry falls back to the entity-property check below unchanged (existence,
    /// plus the read-only rule when <paramref name="allowWriteableFields"/> is false), so a
    /// client-supplied name the server never mapped is still rejected.
    /// </para>
    /// <para>
    /// A <see langword="null"/> map is treated as an empty one, matching how the other map-aware
    /// members of this layer (<c>ApplySorting</c>, <c>QueryFilterService.ValidateFilters</c>)
    /// treat a caller that has no mappings.
    /// </para>
    /// </remarks>
    /// <typeparam name="TEntity">The entity type to validate fields against.</typeparam>
    /// <param name="fields">Comma-separated field names to validate.</param>
    /// <param name="dtoToEntityPropertyMap">DTO-to-entity property name mapping (server-authored; entries may be navigation paths or expressions).</param>
    /// <param name="allowWriteableFields">If false, rejects read-only properties.</param>
    /// <returns>A success result, or a failure with validation errors.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads", Justification = "Grandfathered public overload shipped before v1.152 (RS0026/RS0027 baseline)")]
    public static Result Validate<TEntity>(
        string? fields,
        IReadOnlyDictionary<string, string> dtoToEntityPropertyMap,
        bool allowWriteableFields = false)
        => ValidateFields<TEntity>(fields, dtoToEntityPropertyMap, allowWriteableFields, fieldContract: null);

    /// <summary>
    /// Validates requested field names against the RESPONSE CONTRACT first and
    /// <typeparamref name="TEntity"/> second, resolving DTO-facing names through
    /// <paramref name="dtoToEntityPropertyMap"/> before either (SEC-ADC-09).
    /// </summary>
    /// <typeparam name="TEntity">The entity type to validate fields against.</typeparam>
    /// <param name="fields">Comma-separated field names to validate.</param>
    /// <param name="dtoToEntityPropertyMap">DTO-to-entity property name mapping (server-authored).</param>
    /// <param name="allowWriteableFields">If false, rejects read-only properties.</param>
    /// <param name="fieldContract">
    /// The response contract an unmapped name must belong to. A name the contract does not declare
    /// is rejected before the entity is reflected over, so validation refuses exactly what
    /// <see cref="ApplySorting{TEntity}(IQueryable{TEntity}, string, string, IReadOnlyDictionary{string, string}, Query.QueryFieldContract, Expression{Func{TEntity, object}}, string)"/>
    /// refuses. <see langword="null"/> keeps the historical entity-only check.
    /// </param>
    /// <returns>A success result, or a failure with validation errors.</returns>
    public static Result Validate<TEntity>(
        string? fields,
        IReadOnlyDictionary<string, string> dtoToEntityPropertyMap,
        bool allowWriteableFields,
        Query.QueryFieldContract? fieldContract)
        => ValidateFields<TEntity>(fields, dtoToEntityPropertyMap, allowWriteableFields, fieldContract);

    /// <summary>
    /// Validates a single sort column with exactly the rules
    /// <see cref="ApplySorting{TEntity}(IQueryable{TEntity}, string, string, IReadOnlyDictionary{string, string}, Query.QueryFieldContract, Expression{Func{TEntity, object}}, string)"/>
    /// applies: one name (a comma-separated list is refused, because sorting honors one column),
    /// trimmed, resolved through <paramref name="dtoToEntityPropertyMap"/>, the response contract and
    /// the entity's properties. The field-list validator is not used for this, since it splits and
    /// trims a list the sort would then ignore.
    /// </summary>
    /// <typeparam name="TEntity">The entity type to validate the column against.</typeparam>
    /// <param name="sortColumn">The requested sort column, or null for the default order.</param>
    /// <param name="dtoToEntityPropertyMap">DTO-to-entity property name mapping (server-authored), or null.</param>
    /// <param name="fieldContract">The response contract an unmapped name must belong to, or null.</param>
    /// <returns>A success result, or a failure with validation errors.</returns>
    public static Result ValidateSortColumn<TEntity>(
        string? sortColumn,
        IReadOnlyDictionary<string, string>? dtoToEntityPropertyMap,
        Query.QueryFieldContract? fieldContract)
    {
        if (string.IsNullOrWhiteSpace(sortColumn))
            return Result.Success();

        if (sortColumn.Contains(',', StringComparison.Ordinal))
        {
            return Result.Failure(Error.InvalidEntityField with
            {
                Message = "Only one sort column is accepted.",
                Target = typeof(TEntity).Name,
            });
        }

        List<Error> errors = [];
        ValidateSingleField<TEntity>(sortColumn.Trim(), GetProperties<TEntity>(), dtoToEntityPropertyMap, allowWriteableFields: true, fieldContract, errors);

        return errors.Count == 0
            ? Result.Success()
            : Result.Failure(errors);
    }

    /// <summary>
    /// Shared body of every <c>Validate</c> overload. See the map-aware overload for why a map hit
    /// short-circuits the entity-property check.
    /// </summary>
    private static Result ValidateFields<TEntity>(
        string? fields,
        IReadOnlyDictionary<string, string>? dtoToEntityPropertyMap,
        bool allowWriteableFields,
        Query.QueryFieldContract? fieldContract = null)
    {
        if (string.IsNullOrWhiteSpace(fields))
            return Result.Success();

        var fieldsSet = ParseFields(fields);
        var propertyInfos = GetProperties<TEntity>();

        List<Error> errors = [];

        foreach (string field in fieldsSet)
        {
            ValidateSingleField<TEntity>(field, propertyInfos, dtoToEntityPropertyMap, allowWriteableFields, fieldContract, errors);
        }

        return errors.Count == 0
            ? Result.Success()
            : Result.Failure(errors);
    }

    /// <summary>
    /// Validates one field name: server-authored map entry, then response contract, then the
    /// entity's own property set.
    /// </summary>
    private static void ValidateSingleField<TEntity>(
        string field,
        PropertyInfo[] propertyInfos,
        IReadOnlyDictionary<string, string>? dtoToEntityPropertyMap,
        bool allowWriteableFields,
        Query.QueryFieldContract? fieldContract,
        List<Error> errors)
    {
        // Server-authored mapping wins outright: the mapped value is not a name to reflect over.
        if (dtoToEntityPropertyMap is not null && dtoToEntityPropertyMap.TryGetValue(field, out var mappedPath))
        {
            if (!Query.QueryFieldContract.IsWithinNavigationDepth(mappedPath))
            {
                errors.Add(Error.InvalidEntityField with
                {
                    Message = $"Field '{field}' resolves to a navigation path deeper than {Query.QueryFieldContract.MaxNavigationDepth} segments.",
                    Target = typeof(TEntity).Name
                });
            }

            return;
        }

        // SECURITY (SEC-ADC-09): the RESPONSE contract, not the entity, decides what a client may
        // name. A field the DTO does not declare is refused here even when the entity has it, which
        // is what stops an anonymous caller ordering a public page by a redacted or audit-only
        // column.
        if (fieldContract is not null && !fieldContract.AllowsClientKey(field))
        {
            errors.Add(Error.InvalidEntityField with
            {
                Message = $"Field '{field}' is not part of the response contract for type '{typeof(TEntity).Name}'.",
                Target = typeof(TEntity).Name
            });

            return;
        }

        PropertyInfo? property = propertyInfos
            .FirstOrDefault(p => p.Name.Equals(field, StringComparison.OrdinalIgnoreCase));

        if (property is null)
        {
            errors.Add(Error.InvalidEntityField with
            {
                Message = $"Field '{field}' does not exist on type '{typeof(TEntity).Name}'.",
                Target = typeof(TEntity).Name
            });

            return;
        }

        if (!allowWriteableFields && !property.CanWrite)
        {
            errors.Add(Error.InvalidEntityField with
            {
                Message = $"Field '{field}' on type '{typeof(TEntity).Name}' is read-only and cannot be used for data shaping.",
                Target = typeof(TEntity).Name
            });
        }
    }

    /// <summary>
    /// Validates that the sort direction is either "asc", "desc", or null/empty.
    /// </summary>
    /// <param name="sortDirection">The sort direction to validate.</param>
    /// <returns>A success result, or a validation error.</returns>
    public static Result ValidateSortDirection(string? sortDirection)
    {
        if (string.IsNullOrWhiteSpace(sortDirection))
            return Result.Success();

        if (string.Equals(sortDirection, "asc", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Success();
        }

        List<Error> errors =
        [
            Error.Validation(
                "Error.InvalidSortDirection",
                $"The provided sort direction '{sortDirection}' isn't valid. Allowed values are 'asc' or 'desc'.")
        ];

        return Result.Failure(errors);
    }

    private static HashSet<string> ParseFields(string? fields)
        => fields?
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

    private static PropertyInfo[] GetProperties<TEntity>()
        => PropertiesCache.GetOrAdd(
            typeof(TEntity),
            t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));

    private static PropertyAccessor[] FilterAccessorsByFields(
        PropertyAccessor[] accessors,
        HashSet<string> fieldsSet)
        => [
            .. accessors
                .Where(a => fieldsSet.Contains(a.PropertyName, StringComparer.OrdinalIgnoreCase))
        ];

    /// <summary>
    /// Shaping accessors filtered to a field set, keyed by entity type and normalized field set,
    /// so a repeated <c>fields=</c> request reuses the array instead of re-filtering per call.
    /// </summary>
    /// <remarks>
    /// Capped at <see cref="MaxCacheEntries"/> (512) entries, with no LRU by design: the field-set
    /// half of the key is client-supplied, so an entity with N properties admits up to 2^N distinct
    /// keys. Past the cap, <see cref="GetShapedAccessors"/> filters per request instead of growing
    /// this dictionary further. See <see cref="MaxCacheEntries"/>.
    /// </remarks>
    private static readonly ConcurrentDictionary<(Type EntityType, string Fields), PropertyAccessor[]> ShapedAccessorCache = new();

    /// <summary>
    /// Resolves the accessors to shape with: all of them when no field list was given, otherwise
    /// the cached subset for that field set (or a per-request subset once the cache is at its cap).
    /// </summary>
    private static PropertyAccessor[] GetShapedAccessors<TEntity>(string? fields)
    {
        var accessors = GetAccessors<TEntity>();
        var fieldsSet = ParseFields(fields);

        if (fieldsSet.Count == 0)
            return accessors;

        var key = (typeof(TEntity), NormalizeFieldsKey(fieldsSet));

        // The hit path stays a lock-free TryGetValue; the Count check (which takes every bucket lock
        // on a ConcurrentDictionary) runs only on a miss.
        if (ShapedAccessorCache.TryGetValue(key, out var cached))
            return cached;

        // Past the cap, filter per request rather than admitting another client-shaped key. This
        // path is a single LINQ pass over an already-compiled accessor array (no expression
        // compilation), so an uncached shape costs a scan, not a rebuild.
        // At the cap nothing is admitted, so there is nothing to serialize: answer without the lock.
        if (ShapedAccessorCache.Count >= MaxCacheEntries)
            return FilterAccessorsByFields(accessors, fieldsSet);

        lock (CacheAdmissionLock)
        {
            if (ShapedAccessorCache.TryGetValue(key, out cached))
                return cached;

            if (ShapedAccessorCache.Count >= MaxCacheEntries)
                return FilterAccessorsByFields(accessors, fieldsSet);

            return ShapedAccessorCache.GetOrAdd(
                key,
                static (_, arg) => FilterAccessorsByFields(arg.Accessors, arg.FieldsSet),
                (Accessors: accessors, FieldsSet: fieldsSet));
        }
    }

    /// <summary>
    /// Order- and case-insensitive cache key, so "name,id" and "Id, Name" share one entry rather
    /// than multiplying the cache by however many spellings callers happen to send.
    /// </summary>
    private static string NormalizeFieldsKey(HashSet<string> fieldsSet) =>
        string.Join(',', fieldsSet.Select(f => f.ToUpperInvariant()).Order(StringComparer.Ordinal));
}
