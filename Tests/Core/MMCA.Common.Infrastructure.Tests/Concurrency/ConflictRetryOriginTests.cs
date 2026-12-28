using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;
using MMCA.Common.Shared.Auth;
using static MMCA.Common.Infrastructure.Tests.Concurrency.ConflictRetryDoubles;

namespace MMCA.Common.Infrastructure.Tests.Concurrency;

/// <summary>
/// For whom a fresh scope works: the tenant and the correlation id of the caller's scope when it is
/// given, otherwise of the event or background work being handled, otherwise of the current request.
/// The signed-in user stays who it was.
/// </summary>
public sealed class ConflictRetryOriginTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithTheCallersScope_AFreshScopeHasItsTenantAndCorrelationId()
    {
        await using var host = await StartHostAsync();
        await using var caller = host.NewScope("acme", "corr-1");

        var seen = await RunThreeTimesAsync(host, caller.ServiceProvider);

        seen.Select(view => (view.TenantId, view.CorrelationId)).Should().Equal(
            ("acme", "corr-1"), ("acme", "corr-1"), ("acme", "corr-1"));
    }

    [Fact]
    public async Task InsideAnHttpRequest_AFreshScopeHasItsTenantAndCorrelationId_AndItsUser()
    {
        await using var host = await StartHostAsync();
        await using var request = host.NewScope("acme", "corr-1");
        var user = User(5);
        SetRequest(host, request, user);

        var seen = await RunThreeTimesAsync(host);

        seen.Should().HaveCount(3).And.OnlyContain(view =>
            view.TenantId == "acme" && view.CorrelationId == "corr-1" && ReferenceEquals(view.User, user));
    }

    [Fact]
    public async Task WithTheCallersScopeInsideAnHttpRequest_TheUserIsUnchanged()
    {
        await using var host = await StartHostAsync();
        await using var request = host.NewScope("acme", "corr-1");
        var user = User(5);
        SetRequest(host, request, user);

        var seen = await RunThreeTimesAsync(host, request.ServiceProvider);

        seen.Should().HaveCount(3).And.OnlyContain(view =>
            view.TenantId == "acme" && view.CorrelationId == "corr-1" && ReferenceEquals(view.User, user));
    }

    [Fact]
    public async Task InsideABackgroundHop_AFreshScopeHasItsTenantCorrelationIdAndUser()
    {
        await using var host = await StartHostAsync();
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "acme", "corr-hop");

        var seen = await RunThreeTimesAsync(host);

        seen.Should().HaveCount(3).And.OnlyContain(view =>
            view.TenantId == "acme" && view.CorrelationId == "corr-hop" && view.UserId == 7 && view.User.IsInRole("HopRole"));
    }

    [Fact]
    public async Task InsideAnEventHandler_AFreshScopeHasTheTenantAndCorrelationIdOfTheScopeThatSaved()
    {
        await using var host = await StartHostAsync();
        await using var request = host.NewScope("globex", "corr-request");
        var user = User(5);
        SetRequest(host, request, user);
        await using var saver = host.NewScope("acme", "corr-saver");
        IReadOnlyList<HandlerScopeView> seen = [];
        host.Work.Then = async (_, _, _) => seen = await RunThreeTimesAsync(host);

        await HandlerScopeHost.RaiseAsync(saver.ServiceProvider, Ct, "one");

        seen.Should().HaveCount(3).And.OnlyContain(view =>
            view.TenantId == "acme" && view.CorrelationId == "corr-saver" && ReferenceEquals(view.User, user));
    }

    [Fact]
    public async Task ABackgroundHop_GoesBeforeTheHttpRequest()
    {
        await using var host = await StartHostAsync();
        await using var request = host.NewScope("globex", "corr-request");
        SetRequest(host, request, User(5));
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "acme", "corr-hop");

        var seen = await RunThreeTimesAsync(host);

        seen.Should().HaveCount(3).And.OnlyContain(view => view.TenantId == "acme" && view.CorrelationId == "corr-hop");
    }

    [Fact]
    public async Task TheCallersScope_GoesBeforeTheBackgroundHopAndTheHttpRequest()
    {
        await using var host = await StartHostAsync();
        await using var caller = host.NewScope("acme", "corr-caller");
        await using var request = host.NewScope("initech", "corr-request");
        SetRequest(host, request, User(5));
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "globex", "corr-hop");

        var seen = await RunThreeTimesAsync(host, caller.ServiceProvider);

        seen.Should().HaveCount(3).And.OnlyContain(view => view.TenantId == "acme" && view.CorrelationId == "corr-caller");
    }

    [Fact]
    public async Task ACallersScopeWithNoTenant_GivesAFreshScopeNone_WhateverTheRequestHas()
    {
        await using var host = await StartHostAsync();
        await using var caller = host.NewScope(tenantId: null, "corr-caller");
        await using var request = host.NewScope("globex", "corr-request");
        SetRequest(host, request, User(5));

        var seen = await RunThreeTimesAsync(host, caller.ServiceProvider);

        seen.Should().HaveCount(3).And.OnlyContain(view =>
            view.TenantId == null && !view.IsAllTenants && view.CorrelationId == "corr-caller");
    }

    [Fact]
    public async Task AnAllTenantsCallersScope_GivesAnAllTenantsFreshScope()
    {
        await using var host = await StartHostAsync();
        await using var caller = host.NewScope(tenantId: null, "corr-caller");
        caller.ServiceProvider.GetRequiredService<ITenantContext>().SetAllTenants();

        var seen = await RunThreeTimesAsync(host, caller.ServiceProvider);

        seen.Should().HaveCount(3).And.OnlyContain(view =>
            view.IsAllTenants && view.TenantId == null && view.CorrelationId == "corr-caller");
    }

    [Fact]
    public async Task WithNoCallerAtAll_AFreshScopeHasNoTenant()
    {
        await using var host = await StartHostAsync();

        var seen = await RunThreeTimesAsync(host);

        seen.Should().HaveCount(3).And.OnlyContain(view => view.TenantId == null && view.UserId == null);
    }

    private static async Task<IReadOnlyList<HandlerScopeView>> RunThreeTimesAsync(HandlerScopeHost host, IServiceProvider? callerScope = null)
    {
        List<HandlerScopeView> seen = [];
        await RetryOf(host).RunAsync(
            (services, _) =>
            {
                seen.Add(HandlerWork.Read("attempt", services));
                return seen.Count < 3 ? Task.FromException<int>(ConcurrencyConflict()) : Task.FromResult(1);
            },
            new ConflictRetryOptions { CallerScope = callerScope },
            Ct);
        return seen;
    }

    private static ClaimsPrincipal User(int id) =>
        new(new ClaimsIdentity([new Claim(AuthClaimTypes.Subject, id.ToString(System.Globalization.CultureInfo.InvariantCulture))], "Test"));

    /// <summary>Publishes a request the way ASP.NET Core does, with <paramref name="scope"/> as its scope.</summary>
    private static void SetRequest(HandlerScopeHost host, AsyncServiceScope scope, ClaimsPrincipal user) =>
        host.Services.GetRequiredService<IHttpContextAccessor>().HttpContext =
            new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = user };
}
