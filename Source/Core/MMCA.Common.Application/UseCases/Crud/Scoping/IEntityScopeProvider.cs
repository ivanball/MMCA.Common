using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Specifications;

namespace MMCA.Common.Application.UseCases.Crud.Scoping;

/// <summary>
/// The row scope of one entity type for the current caller: which rows of
/// <typeparamref name="TEntity"/> the caller may read, and therefore change or delete
/// (STRIDE-E-003). Write one per scoped entity type in the module's Application assembly:
/// <c>ScanModuleApplicationServices</c> registers it (scoped, so it can read the current user). With none registered the entity is unscoped and nothing changes.
/// </summary>
/// <typeparam name="TEntity">The scoped entity type.</typeparam>
/// <typeparam name="TIdentifierType">The entity's identifier type.</typeparam>
/// <remarks>
/// <para>
/// One provider serves every path. The built-in update, delete and child-entity handlers apply it
/// in the same query that loads the target (an out-of-scope id answers "not found", exactly like
/// a missing one), so a write sent from a gRPC service, an MCP tool, an internal command or a
/// custom controller action is scoped as well as one from the built-in endpoints. The default
/// <c>EntityControllerBase.GetReadSpecificationAsync</c> returns the same scope, so the read
/// endpoints and the export filter by it too.
/// </para>
/// <para>
/// Return <see langword="null"/> for a caller who is not scoped (an administrator, a system
/// context restored for an internal command). Only the specification's <c>Criteria</c> is
/// applied to a write: includes, ordering and paging on a shaped specification are ignored there.
/// </para>
/// </remarks>
public interface IEntityScopeProvider<TEntity, TIdentifierType>
    where TEntity : AuditableBaseEntity<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>Gets the current caller's scope, or <see langword="null"/> when the caller is unscoped.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The specification every read and write of the entity is filtered by, or <see langword="null"/>.</returns>
    ValueTask<Specification<TEntity, TIdentifierType>?> GetScopeAsync(CancellationToken cancellationToken);
}
