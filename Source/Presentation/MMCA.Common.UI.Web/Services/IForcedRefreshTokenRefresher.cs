using MMCA.Common.UI.Services.Auth.Tokens;

namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// A Blazor Server refresher that can skip validate-or-refresh and make the identity endpoint decide.
/// <see cref="ServerTokenStorageService"/> uses it when it renews a token an API refused: the session
/// cookie still holds that unexpired token, so only a real refresh can tell a locked or revoked account
/// from a transient refusal. The circuit's API calls go server to server, never through the same-origin
/// proxy's own forced refresh, so without this a refused session would never end (Run 23 O-53).
/// </summary>
internal interface IForcedRefreshTokenRefresher : ISessionAwareTokenRefresher
{
    /// <summary>Refreshes from the session cookies even when the access cookie is still unexpired.</summary>
    /// <param name="cancellationToken">A token to cancel the call.</param>
    /// <returns>The new access token, a definitive "no session", or unavailable.</returns>
    Task<TokenAcquisition> TryRefreshAccessTokenAsync(CancellationToken cancellationToken = default);
}
