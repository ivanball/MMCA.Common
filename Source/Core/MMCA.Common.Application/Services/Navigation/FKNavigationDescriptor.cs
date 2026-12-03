using System.Linq.Expressions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Entities;

namespace MMCA.Common.Application.Services.Navigation;

/// <summary>
/// Descriptor for a reference navigation (e.g. <c>Product.Category</c>): the parent holds an
/// optional key of one related entity. Loads the related entities whose
/// <see cref="ChildKeySelector"/> value matches a parent's key and assigns the match, or
/// <see langword="null"/>, to each parent.
/// </summary>
/// <typeparam name="TEntity">The parent entity type.</typeparam>
/// <typeparam name="TChild">The related (referenced) entity type.</typeparam>
/// <typeparam name="TChildId">The related entity's identifier type: a value type (<see langword="int"/>, <see cref="Guid"/>) or a reference type (<see langword="string"/>).</typeparam>
public sealed class FKNavigationDescriptor<TEntity, TChild, TChildId>
    : INavigationDescriptor<TEntity>
    where TChild : AuditableBaseEntity<TChildId>
    where TChildId : notnull
{
    /// <inheritdoc />
    public required string PropertyName { get; init; }

    /// <inheritdoc />
    public bool RequiresChildren => false;

    /// <summary>
    /// Gets the function that reads the parent's key of the related entity, or <see langword="null"/>
    /// when it has none (<c>p =&gt; p.CategoryId</c>). Typed <see cref="object"/> so a nullable
    /// value-type key and a nullable reference key read the same way; a non-null value that is not a
    /// <typeparamref name="TChildId"/> throws on load.
    /// </summary>
    public required Func<TEntity, object?> ParentKeySelector { get; init; }

    /// <summary>
    /// Gets the expression selecting the key on the related entity that the parent's key matches,
    /// usually its primary key (<c>c =&gt; c.Id</c>).
    /// </summary>
    public required Expression<Func<TChild, TChildId>> ChildKeySelector { get; init; }

    /// <summary>Gets the callback that assigns the loaded entity, or <see langword="null"/>, to each parent.</summary>
    public required Action<TEntity, TChild?> AssignAction { get; init; }

    /// <inheritdoc />
    public Task LoadAsync(
        IReadOnlyCollection<TEntity> entities,
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);

        return NavigationLoader.LoadFKPropertyAsync(
            entities,
            ParentKeySelector,
            ChildKeySelector,
            unitOfWork.GetReadRepository<TChild, TChildId>(),
            AssignAction,
            cancellationToken);
    }
}
