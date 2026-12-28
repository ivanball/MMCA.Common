using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Infrastructure.Concurrency;
using MMCA.Common.Infrastructure.Persistence;
using Moq;

namespace MMCA.Common.Testing.Support;

/// <summary>
/// The framework's own <see cref="IConflictRetry"/> for a handler test that does not compose
/// Infrastructure: it runs the real one over the scopes the test hands it, so a test cannot pass on a rule
/// the framework does not have. <see cref="RowVersionConflict"/> and <see cref="UniqueViolation"/> are the
/// failed saves to throw from a mocked unit of work.
/// </summary>
/// <param name="scopes">Opens the scope of every attempt that does not run in the caller's own.</param>
/// <param name="concurrencyConflicts">What counts as a moved row version; the framework's detector when omitted.</param>
/// <param name="uniqueViolations">What counts as a unique violation; the framework's detector when omitted.</param>
public sealed class ConflictRetryStandIn(
    IServiceScopeFactory scopes,
    IConcurrencyConflictDetector? concurrencyConflicts = null,
    IUniqueConstraintViolationDetector? uniqueViolations = null) : IConflictRetry
{
    private readonly ConflictRetry _retry = new(
        scopes ?? throw new ArgumentNullException(nameof(scopes)),
        concurrencyConflicts ?? new EfCoreConcurrencyConflictDetector(),
        uniqueViolations ?? new SqlServerUniqueConstraintViolationDetector(),
        NullLogger<ConflictRetry>.Instance);

    /// <summary>
    /// A retry whose first fresh scope hands out the first provider, the second the second, and every
    /// further one the last. The caller's scope is not one of them: a handler that names it
    /// (<see cref="ConflictRetryOptions.CallerScope"/>) runs its first attempt there.
    /// </summary>
    /// <param name="freshScopes">The services of the fresh scopes, in order; at least one.</param>
    /// <returns>The retry.</returns>
    public static ConflictRetryStandIn Over(params IServiceProvider[] freshScopes)
    {
        ArgumentNullException.ThrowIfNull(freshScopes);
        ArgumentOutOfRangeException.ThrowIfZero(freshScopes.Length);

        var opened = 0;
        var scopes = new Mock<IServiceScopeFactory>();
        scopes.Setup(factory => factory.CreateScope()).Returns(() =>
        {
            var services = freshScopes[Math.Min(opened++, freshScopes.Length - 1)];
            return Mock.Of<IServiceScope>(scope => scope.ServiceProvider == services);
        });
        return new ConflictRetryStandIn(scopes.Object);
    }

    /// <summary>A save that lost to somebody else's, as EF Core reports it. It always runs again.</summary>
    /// <returns>The exception to throw.</returns>
    public static Exception RowVersionConflict() =>
        new DbUpdateConcurrencyException("The database operation was expected to affect 1 row(s), but actually affected 0 row(s).");

    /// <summary>
    /// A save a unique index refused, as EF Core reports it. It runs again only when the handler asks for it
    /// (<see cref="ConflictRetryOptions.RetryUniqueViolations"/>).
    /// </summary>
    /// <returns>The exception to throw.</returns>
    public static Exception UniqueViolation() =>
        new DbUpdateException(
            "An error occurred while saving the entity changes. See the inner exception for details.",
            new InvalidOperationException("Cannot insert duplicate key row in object 'dbo.Row' with unique index 'IX_Row'."));

    /// <inheritdoc />
    public Task<TResult> RunAsync<TResult>(
        Func<IServiceProvider, CancellationToken, Task<TResult>> attempt,
        ConflictRetryOptions? options = null,
        CancellationToken cancellationToken = default) =>
        _retry.RunAsync(attempt, options, cancellationToken);
}
