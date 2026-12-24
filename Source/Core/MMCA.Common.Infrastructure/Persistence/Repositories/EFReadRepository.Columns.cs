using System.Reflection;

namespace MMCA.Common.Infrastructure.Persistence.Repositories;

/// <content>What the database model stores of the entity.</content>
internal partial class EFReadRepository<TEntity, TIdentifierType>
{
    /// <inheritdoc />
    /// <remarks>
    /// Asked of the EF model, never of the CLR property: a property without a setter can be stored (the
    /// mapping names its field) and a settable one can be ignored. A collection and a whole owned value
    /// object have no single column. A reference to another entity counts as stored, because EF orders
    /// by it through its key. The name is matched in any casing, as the validators and the query
    /// builders resolve it.
    /// </remarks>
    public virtual bool HasNoColumn(string propertyName)
    {
        var property = typeof(TEntity).GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

        return property is not null
            && Context.Model.FindEntityType(typeof(TEntity)) is { } entityType
            && entityType.FindProperty(property.Name) is null
            && (entityType.FindNavigation(property.Name) is not { IsCollection: false } reference || reference.TargetEntityType.IsOwned());
    }
}
