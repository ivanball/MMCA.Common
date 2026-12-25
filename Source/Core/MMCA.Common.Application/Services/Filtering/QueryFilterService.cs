using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Services.Filtering;

/// <summary>
/// Applies dynamic query filters using a strategy-per-type pattern.
/// Each .NET property type (string, int, DateTime, etc.) has a dedicated
/// <see cref="IFilterStrategy"/> that knows how to build LINQ Dynamic expressions
/// for its supported operators. The built-in table is fixed; a strongly typed identifier column
/// (ADR-115) and an enumeration column (filtered by member name) resolve their strategy on first use.
/// <para>
/// Supports DTO-to-entity property name mapping and nested property filtering
/// (e.g. <c>"Category.Name"</c>). A nested path is walked segment by segment to its leaf, and the
/// leaf's type picks the strategy, so <c>"Category.Id"</c> filters as a Guid rather than as a
/// string. A path whose leaf cannot be reached is rejected by <c>ValidateFilters</c> as an
/// unknown property.
/// </para>
/// </summary>
public static class QueryFilterService
{
    /// <summary>
    /// The maximum number of filters one request may carry. Well past any real grid (the widest DTO
    /// in either app is nowhere near this), and it bounds the per-request reflection work a caller
    /// can demand, since an unknown name is resolved by reflection rather than memoized. A request
    /// over the cap is refused (<c>Filter.TooMany</c>) before any filter is resolved: dropping the
    /// surplus would silently widen the result set past what the caller asked for.
    /// </summary>
    public const int MaxFilters = 50;

    /// <summary>
    /// Upper bound on <see cref="PropertyCache"/>. The canonical key already limits it to the real
    /// properties of the filtered entity types; past the cap a hit is resolved by reflection per
    /// request rather than admitted, which is correct and only slightly slower. Mirrors the caps in
    /// <c>QueryFieldService</c> and <c>EFReadRepository</c>.
    /// </summary>
    private const int MaxPropertyCacheEntries = 512;

    /// <summary>
    /// Caches RESOLVED PropertyInfo lookups per (entity type, property name) to avoid per-request
    /// reflection overhead. Misses are deliberately not cached: the names probed come from the
    /// client's query string, so a negative cache is an unbounded, never-evicted static dictionary
    /// any caller can grow at will. See <see cref="LookupProperty{TEntity}"/>.
    /// </summary>
    /// <remarks>
    /// The key stores the property's CANONICAL name and compares names case-insensitively, the same
    /// way the reflection lookup resolves them, so every client casing of a real property lands on
    /// one entry (the SEC-Store-14 fix the lookup-selector cache in <c>EFReadRepository</c> carries):
    /// keyed by the probed spelling, each of the 2^N casings of an N-letter name minted its own
    /// never-evicted entry. <see cref="MaxPropertyCacheEntries"/> bounds what remains.
    /// </remarks>
    private static readonly ConcurrentDictionary<(Type EntityType, string PropertyName), PropertyInfo> PropertyCache =
        new(TypeAndNameIgnoreCaseComparer.Instance);

    /// <summary>The built-in strategy per filter value type. Fixed at type initialization.</summary>
    private static readonly FrozenDictionary<Type, IFilterStrategy> BuiltInStrategies =
        new Dictionary<Type, IFilterStrategy>
        {
            [typeof(string)] = new StringFilterStrategy(),
            [typeof(bool)] = new BoolFilterStrategy(),
            [typeof(bool?)] = new BoolFilterStrategy(),
            [typeof(int)] = new NumericFilterStrategy<int>(nullableColumn: false),
            [typeof(int?)] = new NumericFilterStrategy<int>(nullableColumn: true),
            [typeof(long)] = new NumericFilterStrategy<long>(nullableColumn: false),
            [typeof(long?)] = new NumericFilterStrategy<long>(nullableColumn: true),
            [typeof(DateTime)] = new DateTimeFilterStrategy(nullableColumn: false),
            [typeof(DateTime?)] = new DateTimeFilterStrategy(nullableColumn: true),
            [typeof(decimal)] = new NumericFilterStrategy<decimal>(nullableColumn: false),
            [typeof(decimal?)] = new NumericFilterStrategy<decimal>(nullableColumn: true),
            [typeof(Guid)] = new GuidFilterStrategy(nullableColumn: false),
            [typeof(Guid?)] = new GuidFilterStrategy(nullableColumn: true),
            [typeof(Email)] = new ValueObjects.EmailFilterStrategy(),
        }.ToFrozenDictionary();

    /// <summary>
    /// Strategies built on first use for strongly typed identifier (ADR-115) and enumeration columns,
    /// and the absence of one for any other type. Keyed by the model's CLR types, never by client
    /// input, so it is bounded by the model.
    /// </summary>
    private static readonly ConcurrentDictionary<Type, IFilterStrategy?> ModelTypeStrategies = new();

    /// <summary>
    /// Dedicated string strategy instance, used whenever the resolved value type is
    /// <see cref="string"/>: a flat string property, or a nested path whose leaf is one.
    /// </summary>
    private static readonly StringFilterStrategy StringStrategy = new();

    /// <summary>
    /// Applies all filters by resolving the appropriate <see cref="IFilterStrategy"/> for each
    /// filter property's type, resolving an unmapped filter key against
    /// <paramref name="fieldContract"/> rather than against the entity (SEC-Common-25, SEC-ADC-09).
    /// A key the contract does not declare, and any dotted key the map did not author, is dropped
    /// rather than turned into a predicate over a column the response never carries.
    /// </summary>
    /// <typeparam name="TEntity">The entity type being queried.</typeparam>
    /// <param name="query">The base queryable to filter.</param>
    /// <param name="filters">Dictionary of property name to (operator, value) pairs.</param>
    /// <param name="dtoToEntityPropertyMap">Maps DTO property names to entity property paths.</param>
    /// <param name="fieldContract">
    /// The response contract. Passing <see langword="null"/> is an explicit opt-out to entity-wide
    /// reflection, which is only correct for a caller whose filter keys are server-authored; there is
    /// deliberately no overload that omits the argument, so the choice is always visible at the call.
    /// </param>
    /// <returns>The filtered queryable.</returns>
    public static IQueryable<TEntity> ApplyFilters<TEntity>(
        IQueryable<TEntity> query,
        Dictionary<string, (string Operator, string Value)> filters,
        IReadOnlyDictionary<string, string> dtoToEntityPropertyMap,
        QueryFieldContract? fieldContract)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(dtoToEntityPropertyMap);

        foreach (var (key, (op, value)) in filters)
        {
            // An aliased key ("Name~search") is a second filter on the same property: resolve it as
            // the bare key and let it AND with that key's own filter (QueryFilterKeys).
            var property = QueryFilterKeys.PropertyOf(key);

            // Resolve DTO property name to entity property path (e.g. "CategoryName" -> "Category.Name")
            var mappedByServer = dtoToEntityPropertyMap.TryGetValue(property, out var mapped);
            var entityProperty = mappedByServer ? mapped! : property;

            // Same gate ValidateFilters applies, so a caller that skipped validation cannot reach
            // the Dynamic LINQ builder with a key the contract refuses or a path deeper than the
            // ceiling.
            if (!IsAdmissibleKey(mappedByServer, property, entityProperty, fieldContract))
                continue;

            var propertyInfo = ResolvePropertyInfo<TEntity>(property, entityProperty);

            if (propertyInfo is null)
                continue;

            // A dotted path whose leaf cannot be reached is skipped for the same reason an unknown
            // property is: ValidateFilters rejects both, so reaching here means the caller never
            // validated, and applying a filter the query cannot express is worse than dropping it.
            var valueType = ResolveFilterValueType<TEntity>(entityProperty, propertyInfo);
            if (valueType is null)
                continue;

            var opUpper = NormalizeOperator(op);

            // A flat CLIENT key is applied under the property's declared name, so the Dynamic LINQ
            // member access never depends on how the client cased it. A server-authored map entry is
            // applied verbatim: it may be an expression (ADC maps Speaker "FullName" to
            // "(FirstName + \" \" + LastName)" because the entity's own FullName is unmapped), and
            // substituting the property name for it produces a query EF cannot translate.
            var memberPath = mappedByServer || entityProperty.Contains('.', StringComparison.Ordinal)
                ? entityProperty
                : propertyInfo.Name;

            var strategy = ResolveStrategy(valueType);
            if (strategy is not null)
                query = strategy.Apply(query, memberPath, opUpper, value);
        }

        return query;
    }

    /// <summary>
    /// Validates that all filter properties exist and that the requested operators and values are
    /// supported by the corresponding filter strategy, checking each property against
    /// <paramref name="fieldContract"/> (the response contract) before the entity, so validation
    /// refuses exactly what
    /// <see cref="ApplyFilters{TEntity}(IQueryable{TEntity}, Dictionary{string, ValueTuple{string, string}}, IReadOnlyDictionary{string, string}, QueryFieldContract)"/>
    /// drops (SEC-Common-25, SEC-ADC-09).
    /// </summary>
    /// <typeparam name="TEntity">The entity type to validate against.</typeparam>
    /// <param name="filters">The filters to validate.</param>
    /// <param name="dtoToEntityPropertyMap">Maps DTO property names to entity property paths.</param>
    /// <param name="fieldContract">
    /// The response contract, or <see langword="null"/> as an explicit opt-out to the entity-only
    /// check (correct only for server-authored filter keys).
    /// </param>
    /// <returns>A success result, or a failure containing all validation errors.</returns>
    public static Result ValidateFilters<TEntity>(
        Dictionary<string, (string Operator, string Value)>? filters,
        IReadOnlyDictionary<string, string> dtoToEntityPropertyMap,
        QueryFieldContract? fieldContract)
    {
        ArgumentNullException.ThrowIfNull(dtoToEntityPropertyMap);

        if (filters is null || filters.Count == 0)
            return Result.Success();

        // Refused as a whole, before any key is resolved: the cap is what bounds the reflection work.
        if (filters.Count > MaxFilters)
        {
            return Result.Failure(Error.Validation(
                "Filter.TooMany",
                $"A request may carry at most {MaxFilters} filters.",
                source: nameof(ValidateFilters)));
        }

        List<Error> errors = [];

        foreach (var (key, (op, value)) in filters)
            ValidateSingleFilter<TEntity>(QueryFilterKeys.PropertyOf(key), op, value, dtoToEntityPropertyMap, fieldContract, errors);

        return errors.Count == 0
            ? Result.Success()
            : Result.Failure(errors);
    }

    /// <summary>
    /// Whether a filter key may be resolved at all.
    /// <para>
    /// A server-authored map entry is trusted for WHAT it names (the server wrote it) but not for
    /// how deep it goes: past <see cref="QueryFieldContract.MaxNavigationDepth"/> segments every
    /// extra segment is another LEFT JOIN in the emitted SQL, which is the join-explosion load a
    /// self-referencing navigation repeated hundreds of times produces (SEC-Store-13).
    /// </para>
    /// <para>
    /// A key the map did NOT author is client input: it must name a field the response contract
    /// declares and must not be a navigation path at all, so a caller can neither walk the object
    /// graph nor address a column no DTO exposes (SEC-Common-25).
    /// </para>
    /// </summary>
    private static bool IsAdmissibleKey(
        bool mappedByServer,
        string property,
        string entityProperty,
        QueryFieldContract? fieldContract)
    {
        if (!QueryFieldContract.IsWithinNavigationDepth(entityProperty))
            return false;

        return mappedByServer || fieldContract is null || fieldContract.AllowsClientKey(property);
    }

    private static void ValidateSingleFilter<TEntity>(
        string property,
        string op,
        string value,
        IReadOnlyDictionary<string, string> dtoToEntityPropertyMap,
        QueryFieldContract? fieldContract,
        List<Error> errors)
    {
        var mappedByServer = dtoToEntityPropertyMap.TryGetValue(property, out var mapped);
        var entityProperty = mappedByServer ? mapped! : property;

        if (!IsAdmissibleKey(mappedByServer, property, entityProperty, fieldContract))
        {
            errors.Add(Error.Validation(
                "Filter.Property.NotFound",
                $"Filter property '{property}' is not filterable on type '{typeof(TEntity).Name}'.",
                source: nameof(ValidateFilters),
                target: typeof(TEntity).Name));
            return;
        }

        var propertyInfo = ResolvePropertyInfo<TEntity>(property, entityProperty);

        if (propertyInfo is null)
        {
            errors.Add(Error.Validation(
                "Filter.Property.NotFound",
                $"Filter property '{property}' does not exist on type '{typeof(TEntity).Name}'.",
                source: nameof(ValidateFilters),
                target: typeof(TEntity).Name));
            return;
        }

        var opUpper = NormalizeOperator(op);

        // Resolve the type the filter VALUE is compared against, walking a nested path to its leaf.
        // Validation and application must agree on this: a nested non-string leaf routed to the
        // string strategy passes validation for a string-only operator (say IS EMPTY on
        // "Category.Id") and then fails inside Dynamic LINQ at query-build time, which is a 500 for
        // what is really a bad request.
        var valueType = ResolveFilterValueType<TEntity>(entityProperty, propertyInfo);

        // A path whose leaf cannot be reached names a property the entity does not have, so it is
        // the same failure an unknown flat property gets: a 400 naming the path, never a silent
        // fall back to the string strategy on a filter the query cannot express.
        if (valueType is null)
        {
            errors.Add(Error.Validation(
                "Filter.Property.NotFound",
                $"Filter property path '{entityProperty}' does not resolve on type '{typeof(TEntity).Name}' (property '{property}').",
                source: nameof(ValidateFilters),
                target: typeof(TEntity).Name));
            return;
        }

        var strategy = ResolveStrategy(valueType);

        if (strategy is null)
        {
            errors.Add(Error.Validation(
                "Filter.Type.NotSupported",
                $"No filter strategy registered for type '{valueType.Name}' (property '{property}').",
                source: nameof(ValidateFilters),
                target: property));
            return;
        }

        var typeName = valueType.Name;
        ValidateOperatorSupported(strategy, opUpper, op, property, typeName, errors);
        ValidateValueParseable(strategy, opUpper, value, property, typeName, errors);
    }

    /// <summary>
    /// Rejects a filter whose value the strategy cannot apply. Without this the strategy returns the
    /// query unfiltered, so a malformed value widened the response to the full result set instead of
    /// narrowing it to no matches.
    /// </summary>
    private static void ValidateValueParseable(
        IFilterStrategy strategy,
        string opUpper,
        string value,
        string property,
        string typeName,
        List<Error> errors)
    {
        // Only complain about the value once the operator itself is valid, so one bad filter does
        // not produce two errors describing the same mistake.
        if (!strategy.SupportedOperators.Contains(opUpper))
            return;

        if (!strategy.CanParseValue(opUpper, value))
        {
            errors.Add(Error.Validation(
                "Filter.Value.Invalid",
                $"Filter value '{value}' is not valid for property '{property}' (type: {typeName}) with operator '{opUpper}'.",
                source: nameof(ValidateFilters),
                target: property));
        }
    }

    /// <summary>
    /// Resolves the <see cref="PropertyInfo"/> backing a filter: the DTO-facing name first, then the
    /// mapped entity name (its root segment for a nested path like <c>"Category.Name"</c>).
    /// <para>
    /// Shared by <c>ApplyFilters</c> and <c>ValidateFilters</c> so both agree on what
    /// resolves: were the two to fall back differently, a plain rename entry (for example
    /// <c>["Name"] = "Title"</c>) could pass validation and then be silently dropped, returning an
    /// unfiltered result set with a 200.
    /// </para>
    /// <para>
    /// Only SUCCESSFUL lookups are cached. Both names probed here are client-influenced (the filter
    /// key arrives in the query string), so caching misses too would let any caller grow a
    /// process-lifetime static dictionary without bound simply by filtering on names that do not
    /// exist: the request gets a clean 400 back, which makes the growth invisible in error metrics. A
    /// miss costs a reflection lookup instead, which the per-request filter cap
    /// (<see cref="MaxFilters"/>) bounds.
    /// </para>
    /// </summary>
    private static PropertyInfo? ResolvePropertyInfo<TEntity>(string property, string entityProperty)
    {
        var propertyName = entityProperty.Contains('.', StringComparison.Ordinal)
            ? entityProperty.Split('.')[0]
            : entityProperty;

        return LookupProperty<TEntity>(property) ?? LookupProperty<TEntity>(propertyName);
    }

    /// <summary>
    /// Resolves one property name against <typeparamref name="TEntity"/>, memoizing hits only, under
    /// the property's canonical name (see <see cref="PropertyCache"/>).
    /// </summary>
    private static PropertyInfo? LookupProperty<TEntity>(string propertyName)
    {
        if (PropertyCache.TryGetValue((typeof(TEntity), propertyName), out var cached))
            return cached;

        // Case-insensitive, like the sort column, the field contract and the filter dictionary.
        var resolved = typeof(TEntity).GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

        // The Count check (which takes every bucket lock) runs only on a miss, as in QueryFieldService.
        if (resolved is not null && PropertyCache.Count < MaxPropertyCacheEntries)
            PropertyCache.TryAdd((typeof(TEntity), resolved.Name), resolved);

        return resolved;
    }

    /// <summary>
    /// Compares cache keys by entity type and by property name ignoring case, matching the
    /// <see cref="BindingFlags.IgnoreCase"/> reflection lookup the cache memoizes.
    /// </summary>
    private sealed class TypeAndNameIgnoreCaseComparer : IEqualityComparer<(Type EntityType, string PropertyName)>
    {
        public static readonly TypeAndNameIgnoreCaseComparer Instance = new();

        public bool Equals((Type EntityType, string PropertyName) x, (Type EntityType, string PropertyName) y) =>
            x.EntityType == y.EntityType
            && string.Equals(x.PropertyName, y.PropertyName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((Type EntityType, string PropertyName) obj) =>
            HashCode.Combine(obj.EntityType, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PropertyName));
    }

    /// <summary>
    /// Resolves the type a filter value is compared against: for a flat property that is the
    /// property's own type, and for a dotted path (<c>"Category.Name"</c>) it is the LEAF's type,
    /// reached by walking each segment.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="null"/> when the path cannot be walked (a segment is not a public
    /// instance property of the preceding segment's type). That is a filter the query can never
    /// answer, so the caller fails it closed: validation rejects it as an unknown property and
    /// application skips it, rather than guessing at the string strategy and letting Dynamic LINQ
    /// turn a bad request into a 500 at query-build time.
    /// </remarks>
    private static Type? ResolveFilterValueType<TEntity>(string entityProperty, PropertyInfo resolvedRoot)
    {
        if (!entityProperty.Contains('.', StringComparison.Ordinal))
            return resolvedRoot.PropertyType;

        var segments = entityProperty.Split('.');

        // Walk from the path's own root segment rather than from resolvedRoot: the latter may have
        // matched the DTO-facing name instead, and for a nested path the two need not agree.
        var current = LookupProperty<TEntity>(segments[0])?.PropertyType;

        for (var i = 1; i < segments.Length && current is not null; i++)
        {
            current = current
                .GetProperty(segments[i], BindingFlags.Public | BindingFlags.Instance)
                ?.PropertyType;
        }

        return current;
    }

    /// <summary>
    /// Resolves the strategy for a filter value type: the dedicated string instance, a built-in
    /// strategy, or, for a strongly typed identifier (ADR-115) or an enumeration column (nullable or
    /// not), a strategy built on first use and memoized, so neither needs a per-type registration.
    /// The memo is bounded by the number of CLR types the model declares (the type is always a
    /// resolved property's), not by client input.
    /// </summary>
    private static IFilterStrategy? ResolveStrategy(Type propertyType)
    {
        if (propertyType == typeof(string))
            return StringStrategy;

        if (BuiltInStrategies.TryGetValue(propertyType, out var builtIn))
            return builtIn;

        return ModelTypeStrategies.GetOrAdd(propertyType, static type =>
            StronglyTypedIdFilterStrategy.TryCreate(type, out var created) || EnumFilterStrategy.TryCreate(type, out created) ? created : null);
    }

    /// <summary>
    /// Puts an operator into the vocabulary the strategies speak: upper case (so MudBlazor's
    /// lower-case <c>"contains"</c> and <c>"is empty"</c> match) and the comparison SYMBOLS a grid's
    /// number column sends (MudBlazor <c>FilterOperator.Number</c>: <c>=</c>, <c>!=</c>, <c>&gt;</c>,
    /// <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c>) mapped onto their word forms. Done once here, ahead of
    /// both validation and application, so every numeric strategy (int, long and
    /// decimal) accepts both spellings with identical meaning and no client has to translate.
    /// </summary>
    /// <param name="op">The operator as the client sent it.</param>
    /// <returns>The strategy-facing operator.</returns>
    private static string NormalizeOperator(string op) => op.Trim().ToUpperInvariant() switch
    {
        "=" or "==" => "EQUALS",
        "!=" or "<>" => "NOT EQUALS",
        ">" => "GREATER THAN",
        ">=" => "GREATER THAN OR EQUAL",
        "<" => "LESS THAN",
        "<=" => "LESS THAN OR EQUAL",
        var word => word,
    };

    private static void ValidateOperatorSupported(
        IFilterStrategy strategy,
        string opUpper,
        string originalOp,
        string property,
        string typeName,
        List<Error> errors)
    {
        if (!strategy.SupportedOperators.Contains(opUpper))
        {
            errors.Add(Error.Validation(
                "Filter.Operator.NotSupported",
                $"Operator '{originalOp}' is not supported for property '{property}' (type: {typeName}).",
                source: nameof(ValidateFilters),
                target: property));
        }
    }
}
