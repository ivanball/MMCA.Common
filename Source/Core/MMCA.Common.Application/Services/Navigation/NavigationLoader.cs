using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Specifications;

namespace MMCA.Common.Application.Services.Navigation;

/// <summary>
/// Batch-loads related entities for a collection of parents, avoiding N+1 query problems.
/// Supports two relationship types:
/// <list type="bullet">
///   <item><see cref="LoadFKPropertyAsync{TEntity,TChildEntity,TChildIdentifierType}"/>: loads a reference
///     navigation (the parent holds an optional key of one related entity, e.g. Product.CategoryId -> Category).</item>
///   <item><see cref="LoadChildrenPropertyAsync{TEntity,TParentIdentifierType,TChildEntity,TChildIdentifierType}"/>: loads child collections
///     (children reference the parent via FK, e.g. Order -> OrderLines).</item>
/// </list>
/// Both methods build a <c>WHERE childKey IN (...parentKeys)</c> expression tree at runtime
/// to fetch all related entities in a single query, then group results into a lookup dictionary.
/// Compiled expression delegates are cached to avoid repeated compilation overhead.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every load is bounded.</b> The parents are already capped by the query pipeline
/// (<see cref="EntityQueryPipeline.MaxUnboundedResultLimit"/>), and the children of one load are
/// capped at <see cref="MaxChildRowsPerLoad"/> rows, read server-side with one row more than the
/// ceiling so an overflow is detected without materializing the rest. An overflow throws
/// <see cref="InvalidOperationException"/> naming the relationship rather than returning a silently
/// truncated collection: request fewer parents per page, or read the children through their own
/// paged endpoint.
/// </para>
/// <para>
/// A <c>fields=</c> projection is applied by the pipeline after the populator ran, in memory, so
/// these loads always read whole child entities.
/// </para>
/// </remarks>
public static class NavigationLoader
{
    /// <summary>
    /// The most child rows one load reads: ten per parent at the pipeline's parent ceiling
    /// (<see cref="EntityQueryPipeline.MaxUnboundedResultLimit"/>), 10,000 rows.
    /// </summary>
    public const int MaxChildRowsPerLoad = 10 * EntityQueryPipeline.MaxUnboundedResultLimit;

    /// <summary>
    /// Caches compiled expression delegates keyed by source type + member access path,
    /// so that repeated calls for the same FK selector expression avoid recompilation.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Delegate> CompiledExpressionCache = new();

    /// <summary>
    /// Batch-loads a reference navigation for a collection of parent entities. Collects the
    /// distinct non-null keys from the parents, executes a single <c>WHERE key IN (...)</c> query
    /// against the related repository, then assigns the match (or <see langword="null"/>) to each parent.
    /// </summary>
    /// <typeparam name="TEntity">The parent entity type.</typeparam>
    /// <typeparam name="TChildEntity">The related entity type.</typeparam>
    /// <typeparam name="TChildIdentifierType">The related entity's key type, a value type or a reference type.</typeparam>
    /// <param name="parents">The parent entities to populate.</param>
    /// <param name="parentKeySelector">
    /// Extracts the parent's key of the related entity, or <see langword="null"/> when it has none.
    /// Typed <see cref="object"/> so a nullable value-type key (<c>int?</c>) and a nullable reference
    /// key (<c>string?</c>) are both expressed as <c>p =&gt; p.CategoryId</c>; a non-null value of
    /// another type than <typeparamref name="TChildIdentifierType"/> throws.
    /// </param>
    /// <param name="childKeySelector">Expression selecting the key on the related entity that the parent's key matches (used to build the WHERE clause).</param>
    /// <param name="childRepository">Repository to query the related entities from.</param>
    /// <param name="assignAction">Callback to assign the loaded entity, or <see langword="null"/>, to each parent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when all parents have been populated.</returns>
    /// <exception cref="InvalidOperationException">
    /// A parent key is not a <typeparamref name="TChildIdentifierType"/>, or the load matched more than
    /// <see cref="MaxChildRowsPerLoad"/> rows.
    /// </exception>
    public static async Task LoadFKPropertyAsync<TEntity, TChildEntity, TChildIdentifierType>(
        IReadOnlyCollection<TEntity> parents,
        Func<TEntity, object?> parentKeySelector,
        Expression<Func<TChildEntity, TChildIdentifierType>> childKeySelector,
        IReadRepository<TChildEntity, TChildIdentifierType> childRepository,
        Action<TEntity, TChildEntity?> assignAction,
        CancellationToken cancellationToken)
        where TChildEntity : AuditableBaseEntity<TChildIdentifierType>
        where TChildIdentifierType : notnull
    {
        ArgumentNullException.ThrowIfNull(parents);
        ArgumentNullException.ThrowIfNull(parentKeySelector);
        ArgumentNullException.ThrowIfNull(assignAction);

        var parentKeys = parents.Select(parent => KeyOf<TEntity, TChildIdentifierType>(parentKeySelector, parent)).ToList();
        var distinctKeys = parentKeys.Where(key => key.HasKey).Select(key => key.Key).Distinct().ToList();

        if (distinctKeys.Count == 0)
        {
            foreach (var parent in parents)
            {
                assignAction(parent, null);
            }

            return;
        }

        var children = await LoadBoundedAsync<TEntity, TChildEntity, TChildIdentifierType, TChildIdentifierType>(
            distinctKeys, childKeySelector, childRepository, cancellationToken).ConfigureAwait(false);

        var compiledSelector = GetOrCompileExpression(childKeySelector);
        var childrenLookup = children
            .GroupBy(child => compiledSelector(child))
            .ToDictionary(g => g.Key, g => g.First());

        var index = 0;
        foreach (var parent in parents)
        {
            var (hasKey, key) = parentKeys[index++];
            assignAction(parent, hasKey && childrenLookup.TryGetValue(key, out var child) ? child : null);
        }
    }

    /// <summary>
    /// Batch-loads child collection navigation properties for a collection of parent entities.
    /// Collects distinct parent IDs, executes a single <c>WHERE ParentFK IN (...)</c> query,
    /// then assigns the grouped results back to each parent.
    /// </summary>
    /// <typeparam name="TEntity">The parent entity type.</typeparam>
    /// <typeparam name="TParentIdentifierType">The parent's primary key type.</typeparam>
    /// <typeparam name="TChildEntity">The child entity type.</typeparam>
    /// <typeparam name="TChildIdentifierType">The child entity's primary key type.</typeparam>
    /// <param name="parents">The parent entities to populate.</param>
    /// <param name="parentKeySelector">Extracts the primary key from each parent.</param>
    /// <param name="childForeignKeySelector">Expression selecting the parent FK property on the child entity.</param>
    /// <param name="childRepository">Repository to query the child entities from.</param>
    /// <param name="assignAction">Callback to assign the loaded children to each parent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when all parents have been populated.</returns>
    /// <exception cref="InvalidOperationException">The load matched more than <see cref="MaxChildRowsPerLoad"/> rows.</exception>
    public static async Task LoadChildrenPropertyAsync<TEntity, TParentIdentifierType, TChildEntity, TChildIdentifierType>(
        IReadOnlyCollection<TEntity> parents,
        Func<TEntity, TParentIdentifierType> parentKeySelector,
        Expression<Func<TChildEntity, TParentIdentifierType>> childForeignKeySelector,
        IReadRepository<TChildEntity, TChildIdentifierType> childRepository,
        Action<TEntity, List<TChildEntity>> assignAction,
        CancellationToken cancellationToken)
        where TParentIdentifierType : notnull
        where TChildEntity : AuditableBaseEntity<TChildIdentifierType>
        where TChildIdentifierType : notnull
    {
        ArgumentNullException.ThrowIfNull(parents);
        ArgumentNullException.ThrowIfNull(parentKeySelector);
        ArgumentNullException.ThrowIfNull(assignAction);

        var parentIds = parents
            .Select(parentKeySelector)
            .Distinct()
            .ToList();

        if (parentIds.Count == 0)
        {
            foreach (var parent in parents)
            {
                assignAction(parent, []);
            }

            return;
        }

        var children = await LoadBoundedAsync<TEntity, TChildEntity, TChildIdentifierType, TParentIdentifierType>(
            parentIds, childForeignKeySelector, childRepository, cancellationToken).ConfigureAwait(false);

        // Group children by their parent FK for O(1) lookup per parent
        var compiledSelector = GetOrCompileExpression(childForeignKeySelector);
        var childrenLookup = children
            .GroupBy(child => compiledSelector(child))
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var parent in parents)
        {
            assignAction(parent, childrenLookup.TryGetValue(parentKeySelector(parent), out var childList) ? childList : []);
        }
    }

    /// <summary>
    /// Reads the children whose <paramref name="childKeySelector"/> value is one of
    /// <paramref name="keys"/>, at most <see cref="MaxChildRowsPerLoad"/> of them. One row past the
    /// ceiling is read so an overflow is detected server-side and thrown, never truncated.
    /// </summary>
    private static async Task<IReadOnlyCollection<TChildEntity>> LoadBoundedAsync<TEntity, TChildEntity, TChildIdentifierType, TKey>(
        List<TKey> keys,
        Expression<Func<TChildEntity, TKey>> childKeySelector,
        IReadRepository<TChildEntity, TChildIdentifierType> childRepository,
        CancellationToken cancellationToken)
        where TChildEntity : AuditableBaseEntity<TChildIdentifierType>
        where TChildIdentifierType : notnull
    {
        // Build expression: child => keys.Contains(child.Key)
        var parameter = childKeySelector.Parameters[0];
        var body = Expression.Call(
            Expression.Constant(keys),
            typeof(List<TKey>).GetMethod(nameof(List<>.Contains), [typeof(TKey)])!,
            childKeySelector.Body);
        var criteria = Expression.Lambda<Func<TChildEntity, bool>>(body, parameter);

        var children = await childRepository
            .ListAsync(new BoundedChildLoad<TChildEntity, TChildIdentifierType>(criteria), cancellationToken)
            .ConfigureAwait(false);

        if (children.Count > MaxChildRowsPerLoad)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"Loading {typeof(TChildEntity).Name} by {GetMemberPath(childKeySelector.Body)} for {keys.Count} {typeof(TEntity).Name} keys matched more than {MaxChildRowsPerLoad} rows. Request fewer parents per page, or read the children through their own paged endpoint."));
        }

        return children;
    }

    /// <summary>The parent's key as a typed value, or no key when the selector answered <see langword="null"/>.</summary>
    private static (bool HasKey, TKey Key) KeyOf<TEntity, TKey>(Func<TEntity, object?> parentKeySelector, TEntity parent)
        where TKey : notnull =>
        parentKeySelector(parent) switch
        {
            null => (false, default!),
            TKey key => (true, key),
            var other => throw new InvalidOperationException(
                $"A {typeof(TEntity).Name} key selector returned a {other.GetType().Name}; it must return a {typeof(TKey).Name} or null."),
        };

    /// <summary>
    /// The read of one load: the criteria, ordered by the child's primary key (<c>Id</c>) so the
    /// ceiling is deterministic, with one row past <see cref="MaxChildRowsPerLoad"/> so an overflow
    /// is visible.
    /// </summary>
    private sealed class BoundedChildLoad<TChildEntity, TChildIdentifierType> : QuerySpecification<TChildEntity, TChildIdentifierType>
        where TChildEntity : AuditableBaseEntity<TChildIdentifierType>
        where TChildIdentifierType : notnull
    {
        public BoundedChildLoad(Expression<Func<TChildEntity, bool>> criteria)
        {
            Criteria = criteria;
            AddOrderBy(child => child.Id);
            ApplyPaging(0, MaxChildRowsPerLoad + 1);
        }

        public override Expression<Func<TChildEntity, bool>> Criteria { get; }
    }

    /// <summary>
    /// Compiles and caches an expression tree delegate, keyed by source type and member access chain.
    /// Avoids repeated expression compilation calls for the same expression.
    /// </summary>
    private static Func<TSource, TResult> GetOrCompileExpression<TSource, TResult>(Expression<Func<TSource, TResult>> expression)
    {
        var cacheKey = $"{typeof(TSource).FullName}:{GetMemberPath(expression.Body)}";
        return (Func<TSource, TResult>)CompiledExpressionCache.GetOrAdd(
            cacheKey,
            _ => expression.Compile());
    }

    /// <summary>
    /// Extracts a deterministic member access path from an expression body, independent of
    /// the parameter variable name. For example, both <c>x => x.Category.Name</c> and
    /// <c>e => e.Category.Name</c> produce <c>"Category.Name"</c>.
    /// </summary>
    private static string GetMemberPath(Expression expression)
    {
        var parts = new List<string>();
        var current = expression;

        while (current is MemberExpression member)
        {
            parts.Add(member.Member.Name);
            current = member.Expression;
        }

        if (parts.Count > 0)
        {
            parts.Reverse();
            return string.Join('.', parts);
        }

        // Fallback for non-member expressions (unlikely in this codebase)
        return expression.ToString();
    }
}
