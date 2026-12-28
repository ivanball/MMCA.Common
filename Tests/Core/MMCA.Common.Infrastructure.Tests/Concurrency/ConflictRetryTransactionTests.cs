using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;
using MMCA.Common.Shared.Abstractions;
using static MMCA.Common.Infrastructure.Tests.Concurrency.ConflictRetryDoubles;

namespace MMCA.Common.Infrastructure.Tests.Concurrency;

/// <summary>
/// A unit that would run again in a fresh scope cannot be part of a transaction the caller has open:
/// it is refused before the first attempt. A transaction the attempt opens itself is its own business.
/// </summary>
public sealed class ConflictRetryTransactionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithATransactionOpenAroundIt_TheRunIsRefusedBeforeTheFirstAttempt(bool callerScopeGiven)
    {
        await using var host = await StartHostAsync();
        await using var caller = host.NewScope(tenantId: null);
        if (!callerScopeGiven)
        {
            SetRequest(host, caller);
        }

        var options = new ConflictRetryOptions { CallerScope = callerScopeGiven ? caller.ServiceProvider : null };
        var attempts = 0;
        Task<int> RunAsync() => RetryOf(host).RunAsync((_, _) => Task.FromResult(++attempts), options, Ct);

        await InTransactionAsync(caller.ServiceProvider, async () =>
        {
            Func<Task> act = RunAsync;
            await act.Should().ThrowAsync<InvalidOperationException>();
        });

        attempts.Should().Be(0);
        (await RunAsync()).Should().Be(1, "the transaction is over, so nothing stands in the way");
    }

    [Fact]
    public async Task WithTheCallersScopeGiven_ATransactionOfTheRequestsScopeDoesNotCount()
    {
        await using var host = await StartHostAsync();
        await using var request = host.NewScope(tenantId: null);
        await using var caller = host.NewScope(tenantId: null);
        SetRequest(host, request);
        var attempts = 0;

        await InTransactionAsync(request.ServiceProvider, () => RetryOf(host).RunAsync(
            (_, _) => Task.FromResult(++attempts),
            new ConflictRetryOptions { CallerScope = caller.ServiceProvider },
            Ct));

        attempts.Should().Be(1);
    }

    [Fact]
    public async Task ATransactionTheAttemptOpens_IsNotRefused()
    {
        await using var host = await StartHostAsync();
        await using var caller = host.NewScope(tenantId: null);
        var attempts = 0;

        await RetryOf(host).RunAsync(
            async (services, _) =>
            {
                await InTransactionAsync(services, () => ++attempts == 1 ? Task.FromException(ConcurrencyConflict()) : Task.CompletedTask);
                return attempts;
            },
            new ConflictRetryOptions { CallerScope = caller.ServiceProvider },
            Ct);

        attempts.Should().Be(2);
    }

    private static Task<Result> InTransactionAsync(IServiceProvider scope, Func<Task> unit)
    {
        // The host's one database, so the transaction starts on it.
        _ = HandlerScopeHost.Context(scope);
        return scope.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
            async _ =>
            {
                await unit();
                return Result.Success();
            },
            Ct);
    }

    private static void SetRequest(HandlerScopeHost host, AsyncServiceScope scope) =>
        host.Services.GetRequiredService<IHttpContextAccessor>().HttpContext =
            new DefaultHttpContext { RequestServices = scope.ServiceProvider };
}
