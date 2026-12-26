using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Context;

/// <summary>
/// STRIDE-E-005: work captured during a view-as request (ADR-137) must stay read-only when a
/// background hop (an internal command, an outbox row, a broker message) restores it. Before the
/// fix the origin carried no <c>act_sub</c>, so the restored principal read as the viewed user with
/// full write rights and <see cref="ViewAsCommandDecorator{TCommand, TResult}"/> let the command run.
/// </summary>
public sealed class AmbientOriginViewAsTests
{
    private const string ReportsRead = "reports:read";
    private const string StaffId = "42";
    private const string GrantId = "9f2c1d7e-3b4a-4c5d-8e6f-0a1b2c3d4e5f";

    [Fact]
    public void Capture_FromAViewAsPrincipal_RestoresAViewAsPrincipalWithItsPermissions()
    {
        var origin = Capture(ViewAsClaims());

        var restored = AmbientOrigin.BuildPrincipal(origin.UserId, origin.UserRoles, origin.UserPermissions, "Test")!;

        restored.IsViewAs().Should().BeTrue();
        restored.FindFirst(AuthClaimTypes.ViewAsActor)!.Value.Should().Be(StaffId);
        restored.FindFirst(AuthClaimTypes.ViewAsGrant)!.Value.Should().Be(GrantId);
        restored.HasPermissionClaim(ReportsRead).Should().BeTrue();
        restored.FindAll(AuthClaimTypes.Permission).Should().ContainSingle();
    }

    [Fact]
    public void Restore_OfAViewAsCapture_KeepsTheScopeAndScopesOpenedInsideTheHopReadOnly()
    {
        var captured = AmbientOrigin.FlattenPermissions(Principal(ViewAsClaims()));
        using var provider = new ServiceCollection()
            .AddScoped<ITenantContext, TenantContext>()
            .AddScoped<ICorrelationContext, CorrelationContext>()
            .AddScoped<ScopedUserOverride>()
            .BuildServiceProvider();
        using var hopScope = provider.CreateScope();

        using var origin = AmbientOrigin.Restore(hopScope.ServiceProvider, 7, null, captured, null, null, "Test");
        using var inner = provider.CreateScope();

        hopScope.ServiceProvider.GetRequiredService<ScopedUserOverride>().Principal.IsViewAs().Should().BeTrue();
        inner.ServiceProvider.GetRequiredService<ScopedUserOverride>().Principal.IsViewAs().Should().BeTrue();
    }

    [Fact]
    public async Task ACommandRestoredFromAViewAsCapture_IsRefusedByTheViewAsDecorator()
    {
        var origin = Capture(ViewAsClaims());
        var restored = AmbientOrigin.BuildPrincipal(origin.UserId, origin.UserRoles, origin.UserPermissions, "Test")!;
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.User).Returns(restored);
        var inner = new Mock<ICommandHandler<object, Result>>();
        var decorator = new ViewAsCommandDecorator<object, Result>(inner.Object, currentUser.Object);

        var result = await decorator.HandleAsync(new object(), TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        inner.Verify(handler => handler.HandleAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Capture_FromAnOrdinaryPrincipal_StaysTheBareArrayEarlierVersionsRead()
    {
        var origin = Capture(new Claim(AuthClaimTypes.Subject, "7"), new Claim(AuthClaimTypes.Permission, ReportsRead));

        JsonSerializer.Deserialize<string[]>(origin.UserPermissions!).Should().Equal(ReportsRead);
        AmbientOrigin.BuildPrincipal(origin.UserId, null, origin.UserPermissions, "Test")!.IsViewAs().Should().BeFalse();
    }

    [Theory]
    [InlineData("{\"permissions\":[1]}")]
    [InlineData("\"reports:read\"")]
    [InlineData("not json")]
    public void Restore_OfAMalformedPermissionsValue_GrantsNone(string stored) =>
        AmbientOrigin.BuildPrincipal(7, null, stored, "Test")!.FindAll(AuthClaimTypes.Permission).Should().BeEmpty();

    private static Claim[] ViewAsClaims() =>
    [
        new Claim(AuthClaimTypes.Subject, "7"),
        new Claim(AuthClaimTypes.Permission, ReportsRead),
        new Claim(AuthClaimTypes.ViewAsActor, StaffId),
        new Claim(AuthClaimTypes.ViewAsGrant, GrantId),
    ];

    private static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "Bearer"));

    private static InternalCommandOrigin Capture(params Claim[] claims)
    {
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = Principal(claims) } };
        return new InternalCommandOriginCapture(new CurrentUserService(accessor), new TenantContext(), new CorrelationContext()).Capture();
    }
}
