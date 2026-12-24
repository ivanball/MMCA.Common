using System.Security.Claims;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;

/// <summary>
/// Who a handler's own scope acts as. During a web request it reads through to the HTTP principal
/// with every claim (a rebuilt copy would lose <c>mfa</c> and the app's own claims). Inside a
/// background hop it acts as the scope that saved, which is not always the hop.
/// </summary>
public sealed class HandlerScopeUserTests
{
    private const string AppClaim = "department";

    private static readonly DataSourceKey Source = DataSourceKey.Default(DataSource.Sqlite);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Control_DuringARequest_TheHandlerScopeKeepsEveryClaimOfTheHttpPrincipal(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        var user = SteppedUpUser();
        host.SetHttpUser(user);
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "one");

        host.Work.Seen.Should().ContainSingle().Which.User.Should().BeSameAs(user, "no rebuilt copy stands in for the request's principal");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Control_DuringARequest_TheScopeOfAHandlersOwnEventKeepsEveryClaimToo(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        var user = SteppedUpUser();
        host.SetHttpUser(user);
        host.Work.Then = (step, services, ct) =>
            step == "first" ? HandlerScopeHost.RaiseAsync(services, ct, "second") : Task.CompletedTask;
        await using var request = host.NewScope("acme");

        await HandlerScopeHost.RaiseAsync(request.ServiceProvider, Ct, "first");

        host.Work.Seen.Select(s => s.Step).Should().Equal("first", "second");
        host.Work.Seen.Should().OnlyContain(
            s => ReferenceEquals(s.User, user),
            "a dispatch inside a dispatch is still the same web request, not a background hop");
    }

    [Fact]
    public async Task Control_InsideAHop_TheHandlerScopeOfTheHopsOwnSaveActsAsTheHop()
    {
        await using var host = await HandlerScopeHost.StartAsync();
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "acme");

        await HandlerScopeHost.RaiseAsync(hop.ServiceProvider, Ct, "one");

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.UserId.Should().Be(7);
        seen.User.IsInRole("HopRole").Should().BeTrue();
        seen.TenantId.Should().Be("acme");
        seen.CorrelationId.Should().Be("corr-hop");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsideAHop_TheHandlerScopeActsAsTheScopeThatSaved_NotAsTheHop(bool outbox)
    {
        await using var host = await HandlerScopeHost.StartAsync(outbox);
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "acme");
        await using var saver = ScopeActingAs(host, 8, "Speaker", ViewAsPermissions(), "globex", "corr-saver");

        await HandlerScopeHost.RaiseAsync(saver.ServiceProvider, Ct, "one");

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        using var all = new AssertionScope();
        seen.TenantId.Should().Be("globex");
        seen.CorrelationId.Should().Be("corr-saver");
        seen.UserId.Should().Be(8);
        seen.User.IsInRole("Speaker").Should().BeTrue();
        seen.User.IsInRole("HopRole").Should().BeFalse();
        seen.User.HasPermissionClaim("reports:read").Should().BeTrue();
        seen.User.IsViewAs().Should().BeTrue("a view-as saver's handlers stay read-only");
    }

    [Fact]
    public async Task InsideAHop_TheHandlerScopeOfASaverWithNoUser_HasNoUser()
    {
        await using var host = await HandlerScopeHost.StartAsync();
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "acme");
        await using var saver = ScopeActingAs(host, userId: null, null, null, "globex", "corr-saver");

        await HandlerScopeHost.RaiseAsync(saver.ServiceProvider, Ct, "one");

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.UserId.Should().BeNull("work the system saved must not act as the enclosing hop's user");
        seen.TenantId.Should().Be("globex");
    }

    [Fact]
    public async Task InsideAHop_ATenantScopeHandsDownItsOwnTenant()
    {
        await using var host = await HandlerScopeHost.StartAsync();
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "acme");
        using var saver = host.Services.GetRequiredService<IServiceScopeFactory>()
            .CreateTenantScope(new TenantDataSourceTarget(Source, "globex"));

        await HandlerScopeHost.RaiseAsync(saver.ServiceProvider, Ct, "one");

        host.Work.Seen.Should().ContainSingle().Which.TenantId.Should().Be("globex");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsideAHopWithATenant_TheHandlerScopeOfASaverWithNoTenant_IsUnresolved(bool allTenants)
    {
        await using var host = await HandlerScopeHost.StartAsync();
        await using var hop = host.NewScope(tenantId: null);
        using var origin = HandlerScopeHost.EnterHop(hop, userId: 7, "acme");
        using var saver = host.Services.GetRequiredService<IServiceScopeFactory>()
            .CreateTenantScope(new TenantDataSourceTarget(Source, TenantId: null));
        if (allTenants)
        {
            saver.ServiceProvider.GetRequiredService<ITenantContext>().SetAllTenants();
        }

        await HandlerScopeHost.RaiseAsync(saver.ServiceProvider, Ct, "one");

        var seen = host.Work.Seen.Should().ContainSingle().Which;
        seen.TenantId.Should().BeNull("a saver with no tenant hands down none, not the enclosing hop's");
        seen.IsAllTenants.Should().BeFalse();
    }

    /// <summary>A scope that carries its own identity, whatever hop encloses it.</summary>
    private static AsyncServiceScope ScopeActingAs(
        HandlerScopeHost host, int? userId, string? roles, string? permissions, string tenantId, string correlationId)
    {
        using (AmbientOrigin.Suppress())
        {
            var scope = host.Services.CreateAsyncScope();
            AmbientOrigin.Restore(scope.ServiceProvider, userId, roles, permissions, tenantId, correlationId, "Test").Dispose();
            return scope;
        }
    }

    private static string? ViewAsPermissions() => AmbientOrigin.FlattenPermissions(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(AuthClaimTypes.Permission, "reports:read"),
            new Claim(AuthClaimTypes.ViewAsActor, "42"),
            new Claim(AuthClaimTypes.ViewAsGrant, "9f2c1d7e-3b4a-4c5d-8e6f-0a1b2c3d4e5f"),
        ],
        "Test")));

    private static ClaimsPrincipal SteppedUpUser() => new(new ClaimsIdentity(
        [
            new Claim(AuthClaimTypes.Subject, "5"),
            new Claim(ClaimTypes.Role, "Organizer"),
            new Claim(AuthClaimTypes.MultiFactor, AuthClaimTypes.MultiFactorMethodTotp),
            new Claim(AppClaim, "events"),
        ],
        "Test"));
}
