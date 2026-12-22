using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.RabbitMq.Tests.Caching;

/// <summary>The aggregate the consuming service keeps and serves cached reads of.</summary>
public sealed class CatalogBook : AuditableAggregateRootEntity<int>
{
    public string Title { get; init; } = string.Empty;
}

/// <summary>Published by another service: the catalog has a new book.</summary>
[EventName("Proof.BookPublished.v1")]
public sealed record class BookPublished(int BookId, string Title) : BaseIntegrationEvent;

/// <summary>A cacheable read of every title, keyed under the aggregate's cache prefix.</summary>
public sealed record GetBookTitlesQuery : IQueryCacheable
{
    public string CacheKey => EntityCachePrefix.For<CatalogBook>() + "titles";

    // Far longer than the test runs, so an entry never leaves the cache by itself.
    public TimeSpan CacheDuration => TimeSpan.FromMinutes(30);
}

/// <summary>Reads the titles through the registered repository.</summary>
public sealed class GetBookTitlesHandler(IUnitOfWork unitOfWork) : IQueryHandler<GetBookTitlesQuery, Result<IReadOnlyList<string>>>
{
    public async Task<Result<IReadOnlyList<string>>> HandleAsync(GetBookTitlesQuery query, CancellationToken cancellationToken = default)
    {
        var books = await unitOfWork.GetReadRepository<CatalogBook, int>()
            .GetAllAsync(includes: [], orderBy: b => b.Title, cancellationToken: cancellationToken);
        return Result.Success<IReadOnlyList<string>>([.. books.Select(b => b.Title)]);
    }
}

/// <summary>
/// The consumer as an app writes it: store the row in the scope the base opens, then evict the aggregate's
/// cached reads in that same scope.
/// </summary>
public sealed class BookPublishedHandler(
    IServiceScopeFactory scopeFactory,
    BookPublishedHandled handled,
    ILogger<BookPublishedHandler> logger)
    : ScopedIntegrationEventHandlerBase<BookPublished>(scopeFactory, logger)
{
    protected override async Task HandleScopedAsync(BookPublished integrationEvent, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        var unitOfWork = services.GetRequiredService<IUnitOfWork>();
        await unitOfWork.GetRepository<CatalogBook, int>()
            .AddAsync(new CatalogBook { Id = integrationEvent.BookId, Title = integrationEvent.Title }, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        await services.GetRequiredService<IEntityCacheInvalidator>().InvalidateAsync<CatalogBook>(cancellationToken);
        handled.Signal(integrationEvent.BookId);
    }
}

/// <summary>Tells the test that the consumer has finished with an event.</summary>
public sealed class BookPublishedHandled
{
    private readonly TaskCompletionSource<int> _handled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Signal(int bookId) => _handled.TrySetResult(bookId);

    public Task<int> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => _handled.Task.WaitAsync(timeout, cancellationToken);
}

[UseDatabase("Default")]
internal sealed class CatalogBookConfiguration : EntityTypeConfigurationSqlite<CatalogBook, int>;
