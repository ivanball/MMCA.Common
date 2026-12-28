using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Outbox;

namespace MMCA.Common.Infrastructure.Concurrency;

/// <summary><see cref="IConflictRetry"/> over dependency injection scopes.</summary>
/// <param name="scopes">Opens the fresh scopes.</param>
/// <param name="concurrencyConflicts">Recognizes a save refused by a moved concurrency token.</param>
/// <param name="uniqueViolations">Recognizes a save refused by a unique index.</param>
/// <param name="logger">Notes each attempt that is run again.</param>
/// <param name="httpContext">Finds the current request; none outside a web host.</param>
internal sealed partial class ConflictRetry(
    IServiceScopeFactory scopes,
    IConcurrencyConflictDetector concurrencyConflicts,
    IUniqueConstraintViolationDetector uniqueViolations,
    ILogger<ConflictRetry> logger,
    IHttpContextAccessor? httpContext = null) : IConflictRetry
{
    /// <inheritdoc />
    public async Task<TResult> RunAsync<TResult>(
        Func<IServiceProvider, CancellationToken, Task<TResult>> attempt,
        ConflictRetryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);

        var chosen = options ?? new ConflictRetryOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(chosen.MaxAttempts, 1);

        var caller = chosen.CallerScope ?? httpContext?.HttpContext?.RequestServices;
        RefuseInsideTransaction(caller);

        var number = 1;
        while (true)
        {
            try
            {
                return number == 1 && chosen.CallerScope is { } own
                    ? await attempt(own, cancellationToken).ConfigureAwait(false)
                    : await RunInFreshScopeAsync(attempt, chosen.CallerScope, caller, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception conflict) when (number < chosen.MaxAttempts && IsConflict(conflict, chosen))
            {
                RunAgain(logger, number, chosen.MaxAttempts);
                chosen.OnRetry?.Invoke(number, conflict);
            }

            number++;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private bool IsConflict(Exception exception, ConflictRetryOptions options) =>
        concurrencyConflicts.IsConcurrencyConflict(exception)
        || options.RetryUniqueViolations && uniqueViolations.IsUniqueConstraintViolation(exception);

    private static void RefuseInsideTransaction(IServiceProvider? caller)
    {
        if (caller?.GetService<IDbContextFactory>() is DbContextFactory { IsInTransaction: true })
        {
            throw new InvalidOperationException(
                "Work that runs again after a conflict cannot start inside an open transaction: the next attempt has "
                + "a scope of its own, which would not be part of it. Start the transaction inside the attempt instead.");
        }
    }

    private async Task<TResult> RunInFreshScopeAsync<TResult>(
        Func<IServiceProvider, CancellationToken, Task<TResult>> attempt,
        IServiceProvider? callerScope,
        IServiceProvider? caller,
        CancellationToken cancellationToken)
    {
        // An event or background work being handled already hands its context to every scope opened here, and
        // it is nearer than the request it may run in. A scope the caller named is nearer than either.
        var source = callerScope ?? (AmbientOrigin.Current is null ? caller : null);
        using var published = source is null ? null : AmbientOrigin.PublishSaver(OriginOf(source));

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            if (source?.GetService<ITenantContext>() is { IsAllTenants: true })
            {
                scope.ServiceProvider.GetService<ITenantContext>()?.SetAllTenants();
            }

            return await attempt(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private static OutboxOrigin OriginOf(IServiceProvider source)
    {
        var user = source.GetService<ICurrentUserService>();
        return new OutboxOrigin(
            user?.UserId,
            AmbientOrigin.FlattenRoles(user?.Roles),
            AmbientOrigin.FlattenPermissions(user?.User),
            source.GetService<ITenantContext>()?.TenantId,
            source.GetService<ICorrelationContext>()?.CorrelationId);
    }

    // Without the exception: a conflict that is run again is not a fault, and a stack trace would read like one.
    [LoggerMessage(Level = LogLevel.Information, Message = "Save conflict on attempt {Attempt} of {MaxAttempts}; running the work again")]
    private static partial void RunAgain(ILogger logger, int attempt, int maxAttempts);
}
