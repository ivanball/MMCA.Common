using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Auth.Tokens.Renewal;

namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// The Blazor Server <see cref="ITokenStorageService"/>: answers from this scope's own
/// <see cref="ServerTokenStorageService"/>, except when it was resolved in a different scope from the
/// circuit that is calling it. <c>IHttpClientFactory</c> builds the <c>"APIClient"</c> handlers in a
/// handler scope shared by every circuit for the handler's lifetime, so <c>AuthDelegatingHandler</c>'s
/// storage would otherwise be one instance answering for every user, never refreshed and unable to
/// hydrate (it has no circuit JS interop). During a circuit's inbound activity
/// (<see cref="CircuitServicesAccessor"/>) every member forwards to that circuit's own storage, so a
/// call that leaves the bearer to the handler carries the circuit's live, refreshed token. Outside a
/// circuit (the SSR prerender) the own storage answers from the request's cookie, as before.
/// </summary>
/// <param name="scopeServices">The service provider of the scope this instance was resolved in.</param>
/// <param name="own">This scope's storage.</param>
internal sealed class CircuitRoutedTokenStorage(
    IServiceProvider scopeServices,
    ServerTokenStorageService own) : ISessionAwareTokenStorage
{
    /// <inheritdoc />
    /// <remarks>Always this scope's storage: the circuit's own components subscribe in the circuit scope.</remarks>
    public event EventHandler? SessionEnded
    {
        add => own.SessionEnded += value;
        remove => own.SessionEnded -= value;
    }

    /// <inheritdoc />
    /// <remarks>This scope's storage, as for <see cref="SessionEnded"/>.</remarks>
    public event EventHandler<UserClaimsChangedEventArgs>? UserClaimsChanged
    {
        add => own.UserClaimsChanged += value;
        remove => own.UserClaimsChanged -= value;
    }

    /// <inheritdoc />
    public Task<string?> GetAccessTokenAsync() => Target.GetAccessTokenAsync();

    /// <inheritdoc />
    public Task<string?> GetRefreshTokenAsync() => Target.GetRefreshTokenAsync();

    /// <inheritdoc />
    public Task SetTokensAsync(string accessToken, string refreshToken) =>
        Target.SetTokensAsync(accessToken, refreshToken);

    /// <inheritdoc />
    public Task ClearTokensAsync() => Target.ClearTokensAsync();

    /// <inheritdoc />
    public Task<string?> RenewRejectedAccessTokenAsync(string rejectedAccessToken) =>
        Target.RenewRejectedAccessTokenAsync(rejectedAccessToken);

    /// <summary>
    /// The calling circuit's storage when a circuit other than this scope is calling, otherwise this
    /// scope's own. Inside the circuit scope the two providers are the same object, so the circuit's
    /// own components always get their own.
    /// </summary>
    private ServerTokenStorageService Target =>
        CircuitServicesAccessor.Current is { } circuitServices && !ReferenceEquals(circuitServices, scopeServices)
            ? circuitServices.GetRequiredService<ServerTokenStorageService>()
            : own;
}
