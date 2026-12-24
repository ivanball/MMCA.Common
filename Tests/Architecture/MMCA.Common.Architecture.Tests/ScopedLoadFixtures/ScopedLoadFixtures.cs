using System.Linq.Expressions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Entities;
using ProviderScopedFixtureEntity = MMCA.Common.Architecture.Tests.Api.EntityReadScopeDeclarationTestsBaseTests.ProviderScopedFixtureEntity;

namespace MMCA.Common.Architecture.Tests.ScopedLoadFixtures;

/// <summary>Has no scope provider, so nothing that loads it is judged.</summary>
public sealed class UnscopedNote : AuditableBaseEntity<int>;

/// <summary>Violation: loads by id in an async body, which the compiler moves to a nested type.</summary>
public sealed class LoadsByIdUnscoped(IUnitOfWork unitOfWork)
{
    public async Task<bool> HandleAsync(int id, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var repository = unitOfWork.GetReadRepository<ProviderScopedFixtureEntity, int>();
        return await repository.GetByIdAsync(id, [], asTracking: false, cancellationToken) is not null;
    }
}

/// <summary>Violation: a static helper composing on the raw query.</summary>
public static class ReadsRawQueryUnscoped
{
    public static IQueryable<int> Ids(IReadRepository<ProviderScopedFixtureEntity, int> repository) =>
        repository.TableNoTracking.Select(e => e.Id);
}

/// <summary>Violation: a set-based write reaches every row without loading one.</summary>
public sealed class DeletesInBulkUnscoped(IWriteRepository<ProviderScopedFixtureEntity, int> repository)
{
    public Task<int> HandleAsync(CancellationToken cancellationToken) =>
        repository.ExecuteDeleteAsync(e => e.Id > 0, cancellationToken);
}

/// <summary>Compliant: asks for the caller's scope and loads inside it.</summary>
public sealed class LoadsInsideTheScope(IUnitOfWork unitOfWork)
{
    public async Task<bool> HandleAsync(int id, CancellationToken cancellationToken)
    {
        var scope = await EntityScope.GetAsync<ProviderScopedFixtureEntity, int>(unitOfWork, cancellationToken);
        Expression<Func<ProviderScopedFixtureEntity, bool>> where =
            scope is null ? e => e.Id == id : EntityScope.ById(scope, id);
        return await unitOfWork
            .GetReadRepository<ProviderScopedFixtureEntity, int>()
            .FirstOrDefaultAsync(where, cancellationToken: cancellationToken) is not null;
    }
}

/// <summary>Compliant: adds a row and stamps one it was handed, and reads nothing.</summary>
public sealed class OnlyAdds(IRepository<ProviderScopedFixtureEntity, int> repository)
{
    public Task HandleAsync(ProviderScopedFixtureEntity entity, CancellationToken cancellationToken)
    {
        repository.TouchConcurrencyToken(entity);
        return repository.AddAsync(entity, cancellationToken);
    }
}

/// <summary>Compliant: the entity it loads has no scope provider.</summary>
public sealed class LoadsAnUnscopedEntity(IReadRepository<UnscopedNote, int> repository)
{
    public Task<int> HandleAsync(CancellationToken cancellationToken) => repository.CountAsync(cancellationToken);
}
