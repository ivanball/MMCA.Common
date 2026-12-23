using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.SessionCookies;
using MMCA.Common.Tests.Shared.UI;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Web.Services;
using MMCA.Common.UI.Web.Tests.SameOriginProxy;
using Moq;

namespace MMCA.Common.UI.Web.Tests.Services;

/// <summary>
/// The Blazor Server storage the <c>"APIClient"</c> auth handler resolves in the
/// <c>IHttpClientFactory</c> handler scope: one instance shared by every circuit for the handler's
/// lifetime. During a circuit's inbound activity it must answer with THAT circuit's own storage, so a
/// call that leaves the bearer to the handler carries the circuit's current token, and one circuit can
/// never change what another circuit's calls send.
/// </summary>
public sealed class CircuitRoutedTokenStorageTests : IDisposable
{
    private readonly ServiceProvider _root;

    public CircuitRoutedTokenStorageTests()
    {
        var services = new ServiceCollection();
        services.AddScoped<ServerTokenStorageService>(_ => CreateStorage(
            httpContext: null,
            TokenAcquisition.Unavailable));
        services.AddScoped<ITokenStorageService, CircuitRoutedTokenStorage>();
        _root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    public void Dispose()
    {
        CircuitServicesAccessor.Current = null;
        _root.Dispose();
    }

    [Fact]
    public async Task HandlerScopeStorage_DuringACircuitsActivity_AnswersWithThatCircuitsToken()
    {
        using var circuit = _root.CreateScope();
        using var handlerScope = _root.CreateScope();
        var circuitToken = TokenStorageServiceTestsBase.CreateJwt(DateTime.UtcNow.AddMinutes(10));
        await circuit.ServiceProvider.GetRequiredService<ITokenStorageService>().SetTokensAsync(circuitToken, "rt");
        var handlerStorage = handlerScope.ServiceProvider.GetRequiredService<ITokenStorageService>();

        CircuitServicesAccessor.Current = circuit.ServiceProvider;

        (await handlerStorage.GetAccessTokenAsync()).Should().Be(circuitToken,
            "the handler-scope storage answers for the circuit that is calling it");
    }

    [Fact]
    public async Task HandlerScopeStorage_AnswersEachCircuitWithItsOwnToken()
    {
        using var first = _root.CreateScope();
        using var second = _root.CreateScope();
        using var handlerScope = _root.CreateScope();
        var firstToken = TokenStorageServiceTestsBase.CreateJwt(DateTime.UtcNow.AddMinutes(10));
        var secondToken = TokenStorageServiceTestsBase.CreateJwt(DateTime.UtcNow.AddMinutes(11));
        await first.ServiceProvider.GetRequiredService<ITokenStorageService>().SetTokensAsync(firstToken, "rt1");
        await second.ServiceProvider.GetRequiredService<ITokenStorageService>().SetTokensAsync(secondToken, "rt2");
        var handlerStorage = handlerScope.ServiceProvider.GetRequiredService<ITokenStorageService>();

        CircuitServicesAccessor.Current = first.ServiceProvider;
        var seenByFirst = await handlerStorage.GetAccessTokenAsync();
        CircuitServicesAccessor.Current = second.ServiceProvider;
        var seenBySecond = await handlerStorage.GetAccessTokenAsync();

        seenByFirst.Should().Be(firstToken);
        seenBySecond.Should().Be(secondToken);
    }

    [Fact]
    public async Task HandlerScopeStorage_OutsideACircuit_AnswersFromItsOwnStorage()
    {
        using var circuit = _root.CreateScope();
        using var handlerScope = _root.CreateScope();
        await circuit.ServiceProvider.GetRequiredService<ITokenStorageService>()
            .SetTokensAsync(TokenStorageServiceTestsBase.CreateJwt(DateTime.UtcNow.AddMinutes(10)), "rt");
        var handlerStorage = handlerScope.ServiceProvider.GetRequiredService<ITokenStorageService>();

        CircuitServicesAccessor.Current = null;

        (await handlerStorage.GetAccessTokenAsync()).Should().BeNull(
            "with no circuit calling (an SSR prerender) the scope's own storage answers, and it holds nothing");
    }

    [Fact]
    public async Task CircuitScopeStorage_DuringItsOwnActivity_UsesItsOwnInstance()
    {
        using var circuit = _root.CreateScope();
        var storage = circuit.ServiceProvider.GetRequiredService<ITokenStorageService>();
        var token = TokenStorageServiceTestsBase.CreateJwt(DateTime.UtcNow.AddMinutes(10));
        CircuitServicesAccessor.Current = circuit.ServiceProvider;

        await storage.SetTokensAsync(token, "rt");

        (await circuit.ServiceProvider.GetRequiredService<ServerTokenStorageService>().GetAccessTokenAsync())
            .Should().Be(token);
    }

    [Fact]
    public async Task HandlerScopeStorage_RejectedTokenIsRenewedByTheCallingCircuitsStorage()
    {
        using var circuit = _root.CreateScope();
        using var handlerScope = _root.CreateScope();
        var token = TokenStorageServiceTestsBase.CreateJwt(DateTime.UtcNow.AddMinutes(10));
        await circuit.ServiceProvider.GetRequiredService<ITokenStorageService>().SetTokensAsync(token, "rt");
        var handlerStorage = (ISessionAwareTokenStorage)handlerScope.ServiceProvider.GetRequiredService<ITokenStorageService>();
        CircuitServicesAccessor.Current = circuit.ServiceProvider;

        await handlerStorage.RenewRejectedAccessTokenAsync(token);

        (await circuit.ServiceProvider.GetRequiredService<ServerTokenStorageService>().GetAccessTokenAsync())
            .Should().BeNull("the circuit's storage dropped the rejected token (its refresher is unavailable here)");
    }

    // X-06: a renewal usually starts in the handler scope. The calling circuit's menu must hear it, and
    // no other circuit's.
    [Fact]
    public async Task HandlerScopeStorage_WhenTheRenewedTokenHasAnotherRole_NotifiesOnlyTheCallingCircuit()
    {
        var services = new ServiceCollection();
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns((HttpContext?)null);
        services.AddScoped<ServerTokenStorageService>(_ => CreateStorage(
            accessor.Object,
            TokenAcquisition.Acquired(TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddMinutes(15), (ClaimTypes.Role, "Organizer")))));
        services.AddScoped<ITokenStorageService, CircuitRoutedTokenStorage>();
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var circuit = root.CreateScope();
        using var otherCircuit = root.CreateScope();
        using var handlerScope = root.CreateScope();
        var observed = await SignInAsAttendeeAsync(circuit);
        var other = await SignInAsAttendeeAsync(otherCircuit);

        CircuitServicesAccessor.Current = circuit.ServiceProvider;
        await handlerScope.ServiceProvider.GetRequiredService<ITokenStorageService>().GetAccessTokenAsync();

        (await observed.SingleUserAsync()).IsInRole("Organizer").Should().BeTrue();
        other.States.Should().BeEmpty();

        static async Task<TokenStorageServiceTestsBase.ObservedStates> SignInAsAttendeeAsync(IServiceScope scope)
        {
            var storage = scope.ServiceProvider.GetRequiredService<ITokenStorageService>();
            await storage.SetTokensAsync(
                TokenStorageServiceTestsBase.CreateUserJwt(DateTime.UtcNow.AddSeconds(10), (ClaimTypes.Role, "Attendee")),
                "rt");
            return TokenStorageServiceTestsBase.Observe(storage, new JwtAuthenticationStateProvider(storage));
        }
    }

    [Fact]
    public async Task AccessorHandler_PublishesTheCircuitServicesOnlyForTheActivity()
    {
        using var circuit = _root.CreateScope();
        var handler = new CircuitServicesAccessorHandler(circuit.ServiceProvider);
        IServiceProvider? seen = null;
        var activity = handler.CreateInboundActivityHandler(_ =>
        {
            seen = CircuitServicesAccessor.Current;
            return Task.CompletedTask;
        });

        await activity(null!);

        seen.Should().BeSameAs(circuit.ServiceProvider);
        CircuitServicesAccessor.Current.Should().BeNull();
    }

    /// <summary>
    /// One <see cref="ServerTokenStorageService"/> answering two hub connections in turn, as the
    /// handler-scope instance used to: a refresh that cannot run (no circuit JS interop) after an expired
    /// connection cookie must not make memory the source of truth for the next connection, whose own
    /// fresh cookie still answers.
    /// </summary>
    [Fact]
    public async Task UnavailableHydrate_DoesNotStopTheNextConnectionAnsweringFromItsCookie()
    {
        var expired = TokenStorageServiceTestsBase.CreateJwt(DateTime.UtcNow.AddMinutes(-5));
        var fresh = TokenStorageServiceTestsBase.CreateJwt(DateTime.UtcNow.AddMinutes(10));
        HttpContext current = ServerTokenStorageServiceTests.HubConnectionContext(accessToken: expired);
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(() => current);
        var storage = CreateStorage(accessor.Object, TokenAcquisition.Unavailable);

        (await storage.GetAccessTokenAsync()).Should().BeNull();
        current = ServerTokenStorageServiceTests.HubConnectionContext(accessToken: fresh);

        (await storage.GetAccessTokenAsync()).Should().Be(fresh);
    }

    private static ServerTokenStorageService CreateStorage(HttpContext? httpContext, TokenAcquisition outcome)
    {
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(httpContext);
        return CreateStorage(accessor.Object, outcome);
    }

    private static ServerTokenStorageService CreateStorage(IHttpContextAccessor accessor, TokenAcquisition outcome)
    {
        var refresher = new Mock<ISessionAwareTokenRefresher>();
        refresher.Setup(r => r.TryAcquireAccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(outcome);
        var cookieSync = new Mock<ISessionCookieSync>();
        cookieSync.Setup(c => c.SyncAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        cookieSync.Setup(c => c.ClearAsync()).ReturnsAsync(true);
        return new ServerTokenStorageService(
            accessor,
            new CookieTokenReader(accessor, TestCookieProtection.Provider, TimeProvider.System),
            cookieSync.Object,
            refresher.Object,
            timeProvider: null);
    }
}
