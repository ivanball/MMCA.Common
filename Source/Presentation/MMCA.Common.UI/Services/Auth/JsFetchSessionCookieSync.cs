using Microsoft.JSInterop;

namespace MMCA.Common.UI.Services.Auth;

/// <summary>
/// <see cref="ISessionCookieSync"/> implementation for the browser (Blazor Server interactive mode and
/// WebAssembly). The server is the only writer of the HttpOnly session cookies: it writes them when it
/// obtains or rotates the tokens itself, so <see cref="SyncAsync"/> has nothing to send. Clearing fires a
/// browser fetch via JS interop, so the resulting <c>Set-Cookie</c> lands in the user's cookie jar;
/// the script returns whether the endpoint answered 2xx (the clear is tried twice), and an unavailable
/// JS interop (SSR prerender, render-mode transition, disconnected circuit) reports
/// <see langword="false"/>.
/// </summary>
public sealed class JsFetchSessionCookieSync(IJSRuntime jsRuntime) : ISessionCookieSync
{
    private static bool IsInteropUnavailable(Exception ex) =>
        ex is InvalidOperationException or JSDisconnectedException or JSException or OperationCanceledException;

    /// <summary>
    /// Writes nothing and reports success: the browser never posts tokens for the cookies, because the
    /// server already wrote them when it obtained this token pair.
    /// </summary>
    /// <param name="accessToken">The access token (not sent anywhere).</param>
    /// <param name="refreshToken">The refresh token (not sent anywhere).</param>
    /// <returns><see langword="true"/>.</returns>
    public Task<bool> SyncAsync(string accessToken, string refreshToken) => Task.FromResult(true);

    /// <inheritdoc />
    public async Task<bool> ClearAsync()
    {
        try
        {
            return await jsRuntime.InvokeAsync<bool>("mmcaAuthCookie.clear");
        }
        catch (Exception ex) when (IsInteropUnavailable(ex))
        {
            // JS interop unavailable: the cookie was not cleared by this call.
            return false;
        }
    }
}
