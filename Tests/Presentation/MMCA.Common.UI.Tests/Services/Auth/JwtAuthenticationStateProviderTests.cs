#pragma warning disable VSTHRD002 // Synchronous wait in event handler — completed task in tests

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.UI.Services;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;
using Moq;

namespace MMCA.Common.UI.Tests.Services.Auth;

public class JwtAuthenticationStateProviderTests
{
    private readonly Mock<ITokenStorageService> _tokenStorage = new();

    private JwtAuthenticationStateProvider CreateSut() => new(_tokenStorage.Object);

    // ── GetAuthenticationStateAsync ──
    [Fact]
    public async Task GetAuthenticationStateAsync_WithNoToken_ReturnsAnonymous()
    {
        _tokenStorage.Setup(t => t.GetAccessTokenAsync()).ReturnsAsync((string?)null);

        var sut = CreateSut();
        var state = await sut.GetAuthenticationStateAsync();

        state.User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task GetAuthenticationStateAsync_WithEmptyToken_ReturnsAnonymous()
    {
        _tokenStorage.Setup(t => t.GetAccessTokenAsync()).ReturnsAsync(string.Empty);

        var sut = CreateSut();
        var state = await sut.GetAuthenticationStateAsync();

        state.User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task GetAuthenticationStateAsync_WithInvalidToken_ReturnsAnonymous()
    {
        _tokenStorage.Setup(t => t.GetAccessTokenAsync()).ReturnsAsync("not-a-jwt");

        var sut = CreateSut();
        var state = await sut.GetAuthenticationStateAsync();

        state.User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task GetAuthenticationStateAsync_WithExpiredToken_ReturnsAnonymous()
    {
        var expiredToken = GenerateToken(DateTime.UtcNow.AddHours(-1));
        _tokenStorage.Setup(t => t.GetAccessTokenAsync()).ReturnsAsync(expiredToken);

        var sut = CreateSut();
        var state = await sut.GetAuthenticationStateAsync();

        state.User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    // The given clock decides, not the machine's: one start lies years behind it and one years ahead.
    [Theory]
    [InlineData(2020)]
    [InlineData(2060)]
    public async Task GetAuthenticationStateAsync_OnceTheGivenClockPassesTheTokensEnd_ReturnsAnonymous(int year)
    {
        var start = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(start);
        _tokenStorage.Setup(t => t.GetAccessTokenAsync()).ReturnsAsync(GenerateToken(start.UtcDateTime.AddMinutes(15)));
        var sut = new JwtAuthenticationStateProvider(_tokenStorage.Object, timeProvider: clock);

        (await sut.GetAuthenticationStateAsync()).User.Identity!.IsAuthenticated.Should().BeTrue();

        clock.Advance(TimeSpan.FromMinutes(16));
        (await sut.GetAuthenticationStateAsync()).User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task GetAuthenticationStateAsync_WithValidToken_ReturnsAuthenticated()
    {
        var token = GenerateToken(DateTime.UtcNow.AddHours(1));
        _tokenStorage.Setup(t => t.GetAccessTokenAsync()).ReturnsAsync(token);

        var sut = CreateSut();
        var state = await sut.GetAuthenticationStateAsync();

        state.User.Identity!.IsAuthenticated.Should().BeTrue();
    }

    [Fact]
    public async Task GetAuthenticationStateAsync_WithValidToken_ContainsClaims()
    {
        var token = GenerateToken(DateTime.UtcNow.AddHours(1), "test@example.com", "Admin");
        _tokenStorage.Setup(t => t.GetAccessTokenAsync()).ReturnsAsync(token);

        var sut = CreateSut();
        var state = await sut.GetAuthenticationStateAsync();

        state.User.FindFirst(ClaimTypes.Email)?.Value.Should().Be("test@example.com");
        state.User.FindFirst(ClaimTypes.Role)?.Value.Should().Be("Admin");
    }

    [Fact]
    public async Task GetAuthenticationStateAsync_WhenStorageThrows_ReturnsAnonymous()
    {
        _tokenStorage.Setup(t => t.GetAccessTokenAsync()).ThrowsAsync(new InvalidOperationException("JS interop"));

        var sut = CreateSut();
        var state = await sut.GetAuthenticationStateAsync();

        state.User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    // ── NotifyUserAuthentication ──
    [Fact]
    public void NotifyUserAuthentication_RaisesAuthenticationStateChanged()
    {
        var sut = CreateSut();
        var token = GenerateToken(DateTime.UtcNow.AddHours(1), "user@test.com");

        AuthenticationState? receivedState = null;
        sut.AuthenticationStateChanged += task => receivedState = task.GetAwaiter().GetResult();

        sut.NotifyUserAuthentication(token);

        receivedState.Should().NotBeNull();
        receivedState!.User.Identity!.IsAuthenticated.Should().BeTrue();
    }

    // ── NotifyUserLogout ──
    [Fact]
    public void NotifyUserLogout_RaisesAnonymousState()
    {
        var sut = CreateSut();

        AuthenticationState? receivedState = null;
        sut.AuthenticationStateChanged += task => receivedState = task.GetAwaiter().GetResult();

        sut.NotifyUserLogout();

        receivedState.Should().NotBeNull();
        receivedState!.User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    // ── A-34: a session the storage reports ended on the server ──
    [Fact]
    public async Task WhenTheStorageReportsTheSessionEnded_NotifiesAnonymous()
    {
        var storage = new SessionEndingStorage();
        var sut = new JwtAuthenticationStateProvider(storage);
        Task<AuthenticationState>? notified = null;
        sut.AuthenticationStateChanged += task => notified = task;

        storage.EndSession();

        notified.Should().NotBeNull();
        (await notified!).User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    // ── Store Run 3 D7: a session that ended forgets the list-page search and filters ──
    [Fact]
    public async Task WhenTheStorageReportsTheSessionEnded_ForgetsTheListPageStateAndNotifiesAnonymous()
    {
        var storage = new SessionEndingStorage();
        var interop = new BunitJSInterop();
        var module = interop.SetupModule("./_content/MMCA.Common.UI/nav-interop.js");
        module.SetupVoid("sessionRemoveByPrefix", _ => true).SetVoidResult();
        var listPageState = new ListPageStateService(interop.JSRuntime);
        listPageState.SaveState("/my-orders", new ListPageState { Filters = new Dictionary<string, string> { ["search"] = "previous account" } });
        var sut = new JwtAuthenticationStateProvider(storage, listPageState);
        Task<AuthenticationState>? notified = null;
        sut.AuthenticationStateChanged += task => notified = task;

        storage.EndSession();

        listPageState.GetState("/my-orders").Should().BeNull("the in-memory copy belongs to the session that ended");
        module.Invocations["sessionRemoveByPrefix"].Should().ContainSingle()
            .Which.Arguments.Should().ContainSingle().Which.Should().Be("mmca.lps:");
        notified.Should().NotBeNull();
        (await notified!).User.Identity!.IsAuthenticated.Should().BeFalse();
    }

    /// <summary>A storage whose session the test ends on demand.</summary>
    private sealed class SessionEndingStorage : ISessionAwareTokenStorage
    {
        public event EventHandler? SessionEnded;

        public void EndSession() => SessionEnded?.Invoke(this, EventArgs.Empty);

        public Task<string?> GetAccessTokenAsync() => Task.FromResult<string?>(null);

        public Task<string?> GetRefreshTokenAsync() => Task.FromResult<string?>(null);

        public Task SetTokensAsync(string accessToken, string refreshToken) => Task.CompletedTask;

        public Task ClearTokensAsync() => Task.CompletedTask;
    }

    // ── Helpers ──
    private static string GenerateToken(
        DateTime expires,
        string? email = null,
        string? role = null)
    {
        var key = new SymmetricSecurityKey(new byte[32]);
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim> { new("sub", "1") };
        if (email is not null)
            claims.Add(new Claim(ClaimTypes.Email, email));
        if (role is not null)
            claims.Add(new Claim(ClaimTypes.Role, role));

        var token = new JwtSecurityToken(
            issuer: "test",
            audience: "test",
            claims: claims,
            expires: expires,
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
