using System.Diagnostics;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.API.Middleware;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Aspire.Caching;
using MMCA.Common.Infrastructure;
using MMCA.Common.Shared.Resilience;
using StackExchange.Redis;

namespace MMCA.Common.ServiceHost.Tests.Dependencies;

/// <summary>
/// A host whose Redis is really unreachable (a closed local port), wired as a service host wires it.
/// The deleted-user check runs on every authenticated internal call, so it must cost one short client
/// timeout for the first request and nothing for the next ones.
/// </summary>
public sealed class UnreachableRedisTests
{
    [Fact]
    public async Task DeletedUserCheck_WaitsOnceForTwoSeconds_ThenPassesRequestsAtOnce()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:redis"] = "127.0.0.1:1,abortConnect=false,connectTimeout=500,connectRetry=1",
        });
        builder.AddRedisCaching();
        builder.Services.AddLogging();
        builder.Services.AddCaching(builder.Configuration);
        builder.Services.AddCommonHybridCacheWhenRedisConfigured(builder.Configuration);
        using var host = builder.Build();

        // Connecting is start-up cost, not part of the request.
        _ = host.Services.GetRequiredService<IConnectionMultiplexer>();

        var first = await SendAsync(host.Services);
        first.Passed.Should().BeTrue("a cache outage must not refuse a signed-in user");
        first.Elapsed.Should().BeLessThan(HttpResilienceDefaults.GrpcCallDeadline, "the internal call that carries this request must not expire first");

        var second = await SendAsync(host.Services);
        second.Passed.Should().BeTrue();
        second.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500), "the open circuit answers without waiting on Redis");
    }

    private static async Task<(bool Passed, TimeSpan Elapsed)> SendAsync(IServiceProvider services)
    {
        var passed = false;
        var middleware = new SoftDeletedUserMiddleware(_ =>
        {
            passed = true;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext { RequestServices = services };
        var started = Stopwatch.GetTimestamp();

        await middleware.InvokeAsync(
            context,
            new SignedInUser(),
            services.GetRequiredService<ICacheService>(),
            NullLogger<SoftDeletedUserMiddleware>.Instance);

        return (passed, Stopwatch.GetElapsedTime(started));
    }

    private sealed class SignedInUser : ICurrentUserService
    {
        public ClaimsPrincipal User { get; } = new(new ClaimsIdentity("test"));

        public UserIdentifierType? UserId => 7;

        public string? Role => null;

        public T? GetClaimValue<T>(string claimType)
            where T : struct, IParsable<T> => null;
    }
}
