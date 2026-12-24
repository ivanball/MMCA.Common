using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Testing.Tests.Registrations;

// The registration shapes ScopedCaptureCheckTests registers. Only their constructors matter.
internal sealed class ProbeEvent : IDomainEvent
{
    public DateTime DateOccurred { get; init; }

    public Guid MessageId { get; init; }
}

internal interface IUnitOfWorkProbe;

internal sealed class UnitOfWorkProbe : IUnitOfWorkProbe;

internal interface IRepositoryProbe<TEntity>
{
    TEntity? Current { get; }
}

internal sealed class RepositoryProbe<TEntity> : IRepositoryProbe<TEntity>
{
    public TEntity? Current { get; init; }
}

internal interface ICacheProbe<TEntity>
{
    TEntity? Current { get; }
}

internal interface ILookupProbe;

internal interface IRuleProbe;

internal sealed class ScopedRule : IRuleProbe;

internal sealed class SingletonRule : IRuleProbe;

/// <summary>A handler that keeps what its constructor took, so every dependency is a real one.</summary>
internal abstract class ProbeHandler(params object?[] dependencies) : IDomainEventHandler<ProbeEvent>
{
    public IReadOnlyList<object?> Dependencies { get; } = dependencies;

    public Task HandleAsync(ProbeEvent domainEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class UnitOfWorkHandler(IUnitOfWorkProbe unitOfWork) : ProbeHandler(unitOfWork);

internal sealed class SecondUnitOfWorkHandler(IUnitOfWorkProbe unitOfWork) : ProbeHandler(unitOfWork);

internal sealed class KeyedUnitOfWorkHandler([FromKeyedServices("orders")] IUnitOfWorkProbe unitOfWork) : ProbeHandler(unitOfWork);

internal sealed class RepositoryHandler(IRepositoryProbe<ProbeEvent> repository) : ProbeHandler(repository);

internal sealed class RulesHandler(IEnumerable<IRuleProbe> rules) : ProbeHandler(rules);

internal sealed class LookupHandler(ILookupProbe lookup) : ProbeHandler(lookup);

internal sealed class ScopeFactoryHandler(IServiceScopeFactory scopeFactory, IServiceProvider provider)
    : ProbeHandler(scopeFactory, provider);

internal sealed class TwoConstructorHandler : ProbeHandler
{
    public TwoConstructorHandler()
    {
    }

    public TwoConstructorHandler(IUnitOfWorkProbe unitOfWork, ILookupProbe lookup)
        : base(unitOfWork, lookup)
    {
    }
}

internal sealed class UnitOfWorkLookup(IUnitOfWorkProbe unitOfWork) : ILookupProbe
{
    public IUnitOfWorkProbe UnitOfWork { get; } = unitOfWork;
}

internal sealed class UnitOfWorkCache<TEntity>(IUnitOfWorkProbe unitOfWork) : ICacheProbe<TEntity>
{
    public TEntity? Current { get; init; }

    public IUnitOfWorkProbe UnitOfWork { get; } = unitOfWork;
}

internal sealed class RepositoryCache<TEntity>(IRepositoryProbe<TEntity> repository) : ICacheProbe<TEntity>
{
    public TEntity? Current { get; init; }

    public IRepositoryProbe<TEntity> Repository { get; } = repository;
}

internal sealed class CycleLeft(CycleRight right)
{
    public CycleRight Right { get; } = right;
}

internal sealed class CycleRight(CycleLeft left)
{
    public CycleLeft Left { get; } = left;
}
