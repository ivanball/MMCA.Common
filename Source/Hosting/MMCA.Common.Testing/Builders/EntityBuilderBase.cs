using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Testing.Builders;

/// <summary>
/// Base class for fluent entity builders used in tests. Subclasses configure
/// sensible defaults so tests only specify the properties they care about.
/// </summary>
/// <typeparam name="TBuilder">The concrete builder type (for fluent chaining).</typeparam>
/// <typeparam name="TEntity">The entity type being built.</typeparam>
public abstract class EntityBuilderBase<TBuilder, TEntity>
    where TBuilder : EntityBuilderBase<TBuilder, TEntity>
{
    /// <summary>
    /// Builds the entity using the configured values. Throws if the domain
    /// factory method returns a failure result.
    /// </summary>
    /// <returns>The fully constructed entity.</returns>
    public abstract TEntity Build();

    /// <summary>
    /// Returns the entity of a successful factory result. For a refused one it throws with the
    /// factory's own errors, so a test with invalid builder values fails where the entity is built.
    /// </summary>
    /// <param name="result">What the entity's factory method returned.</param>
    /// <returns>The created entity.</returns>
    protected static TEntity Created(Result<TEntity> result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result is { IsSuccess: true, Value: { } entity }
            ? entity
            : throw new InvalidOperationException(
                $"The {typeof(TEntity).Name} factory refused the builder's values: "
                + string.Join("; ", result.Errors.Select(error => $"{error.Code}: {error.Message}")));
    }
}
