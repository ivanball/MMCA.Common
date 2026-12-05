using System.Net.Http.Headers;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Capabilities.Files;
using MudBlazor;

namespace MMCA.Common.UI.Components.Forms;

/// <summary>
/// Downloads a file produced by an API endpoint. Browsers get a plain download link to the
/// endpoint (the response's attachment disposition does the rest). Native heads cannot download
/// through the WebView, so they fetch the bytes over the API client and hand them to the head's
/// <see cref="ISensitiveFileSaver"/>, which stages them in the head's dedicated, purged folder and
/// opens the share sheet, where "save to Files", "open in Calendar" and the rest live on both
/// platforms. Callers supply the endpoint, the file name, the MIME type and the labels; the button
/// itself knows nothing about what the payload is.
/// </summary>
public partial class ApiFileDownloadButton
{
    /// <summary>The default for <see cref="MaxBytes"/>: 25 MiB.</summary>
    public const long DefaultMaxBytes = 25L * 1024 * 1024;

    /// <summary>Relative API path of the endpoint producing the file, e.g. <c>Sessions/42/ics</c>.</summary>
    [Parameter]
    [EditorRequired]
    public string RelativeApiPath { get; set; } = string.Empty;

    /// <summary>
    /// File name the saved or staged file carries, e.g. <c>session-42.ics</c>.
    /// <para>
    /// Directory segments and rooted paths are stripped to the file name before the fetch, so a value
    /// built from entity data cannot steer the write out of the staging folder.
    /// </para>
    /// </summary>
    [Parameter]
    [EditorRequired]
    public string FileName { get; set; } = string.Empty;

    /// <summary>Title shown on the native share sheet.</summary>
    [Parameter]
    [EditorRequired]
    public string ShareTitle { get; set; } = string.Empty;

    /// <summary>
    /// MIME type handed to the native share sheet, which uses it to pick the target apps.
    /// Defaults to <c>application/octet-stream</c>; pass the real type (e.g. <c>text/calendar</c>)
    /// whenever a specific app should be offered.
    /// </summary>
    [Parameter]
    public string ContentType { get; set; } = "application/octet-stream";

    /// <summary>Button icon. Defaults to the generic download glyph.</summary>
    [Parameter]
    public string Icon { get; set; } = Icons.Material.Filled.Download;

    /// <summary>Button size. Defaults to <see cref="MudBlazor.Size.Small"/>, matching the other detail-page affordances.</summary>
    [Parameter]
    public Size Size { get; set; } = Size.Small;

    /// <summary>
    /// Accessible name for the icon button (WCAG 4.1.2: an icon-only control must carry one).
    /// Defaults to the localized "Download" label; pass the caller's own wording
    /// (e.g. "Add to calendar") when the generic one would not say what the file is.
    /// </summary>
    [Parameter]
    public string? AriaLabel { get; set; }

    /// <summary>
    /// Toast shown on a native head when no share surface accepted the file. Defaults to the
    /// localized generic sentence.
    /// </summary>
    [Parameter]
    public string? UnavailableMessage { get; set; }

    /// <summary>
    /// Toast shown when the download or the temp-file staging failed. Defaults to the localized
    /// generic sentence.
    /// </summary>
    [Parameter]
    public string? FailureMessage { get; set; }

    /// <summary>
    /// Named <see cref="System.Net.Http.IHttpClientFactory"/> client used for the native fetch.
    /// Defaults to the framework's <c>APIClient</c> (bearer token + culture header).
    /// </summary>
    [Parameter]
    public string HttpClientName { get; set; } = "APIClient";

    /// <summary>
    /// Whether the endpoint needs the caller's bearer token. Defaults to <see langword="false"/>: the
    /// browser gets the plain download link, which streams a large file without loading it into
    /// memory but carries cookies only, never an Authorization header. When <see langword="true"/>
    /// the browser branch renders no link; a click fetches through the <see cref="HttpClientName"/>
    /// client (the one the native branch uses) with the bearer read from the component's own token
    /// storage and set on the request, so it is the signed-in user's token on every head, a Blazor
    /// Server circuit included, and saves the bytes through the head's <see cref="ISensitiveFileSaver"/>
    /// (the browser saver registered by <c>AddBrowserDeviceCapabilities</c>). The native branch is the
    /// same either way.
    /// </summary>
    [Parameter]
    public bool RequiresAuthentication { get; set; }

    /// <summary>
    /// The largest payload the client-side fetch (a native head, or a browser with
    /// <see cref="RequiresAuthentication"/>) will hold in memory. The fetch buffers the whole file
    /// before saving or staging it, which on a Blazor Server circuit is server memory per click, so a
    /// larger response is refused with the failure toast: up front from its <c>Content-Length</c>,
    /// or as soon as a chunked body passes the cap. Defaults to <see cref="DefaultMaxBytes"/>. The plain
    /// browser link is not affected: the browser streams that download itself.
    /// </summary>
    [Parameter]
    public long MaxBytes { get; set; } = DefaultMaxBytes;

    private bool _isExporting;

    // Resolved optionally: a host or a component test that registers no token storage still gets the
    // handler's own bearer, exactly as before.
    [Inject]
    private IServiceProvider Services { get; set; } = default!;

    private string AccessibleLabel => AriaLabel ?? L["Button.Download.Aria"].Value;

    // The anchor is a plain top-level navigation, so it carries cookies but never an Authorization
    // header. On a WebAssembly client of a host running the same-origin API proxy the link targets
    // the proxy (the same base the "APIClient" uses): the browser sends the HttpOnly session cookie
    // and the proxy attaches the real bearer server-side, so an authenticated download works without
    // a token in script. Everywhere else browsers need the EXTERNAL gateway URL: WasmApiEndpoint on
    // the Server head (its ApiEndpoint may be container-internal in prod), ApiEndpoint on the WASM
    // head (already the browser-reachable value fetched from /client-config).
    private string BrowserDownloadUrl
    {
        get
        {
            var settings = ApiOptions.Value;
            var baseUrl = settings.SameOriginApiEndpoint ?? settings.WasmApiEndpoint ?? settings.ApiEndpoint;
            return string.IsNullOrWhiteSpace(baseUrl)
                ? RelativeApiPath
                : new Uri(new Uri(baseUrl), RelativeApiPath).OriginalString;
        }
    }

    // The click path of every head that does not use the plain link: a native head (staged and shared)
    // and a browser with RequiresAuthentication (saved through JS). Both fetch through the
    // authenticated API client and hand the bytes to the head's ISensitiveFileSaver.
    private async Task DownloadThroughClientAsync()
    {
        if (_isExporting || string.IsNullOrWhiteSpace(RelativeApiPath))
        {
            return;
        }

        _isExporting = true;
        try
        {
            // Sanitized BEFORE the fetch: a name that cannot be saved must not cost a download.
            var safeName = SafeFileName.Reduce(FileName);
            if (safeName is null)
            {
                WarnDownloadFailed();
                return;
            }

            var bytes = await FetchAsync();
            if (bytes is null)
            {
                WarnDownloadFailed();
                return;
            }

            if (!await FileSaver.SaveAsync(safeName, ContentType, bytes, ShareTitle))
            {
                // No surface took the file: no share target accepted it, the browser circuit is gone,
                // or the head registered no saver.
                Toast.Warning(UnavailableMessage ?? L["Snackbar.ShareUnavailable"].Value);
            }
        }
        catch (HttpRequestException)
        {
            WarnDownloadFailed();
        }
        catch (OperationCanceledException)
        {
            // No token is passed to the download, so this is the HttpClient timeout, not a
            // disposal. Report it rather than swallowing it: the user tapped and got nothing.
            WarnDownloadFailed();
        }
#pragma warning disable CA1031 // OnClick callback: on the native heads an escaping exception is fatal to the host
        catch (Exception)
#pragma warning restore CA1031
        {
            // The saver throws on a failed staging write (IOException, UnauthorizedAccessException)
            // or a failed browser save, and the share sheet runs here too. This is an OnClick callback on the native heads, where
            // an unhandled exception is fatal to the host, so nothing may escape.
            WarnDownloadFailed();
        }
        finally
        {
            _isExporting = false;
        }
    }

    /// <summary>
    /// Reads the file through the <see cref="HttpClientName"/> client. When
    /// <see cref="RequiresAuthentication"/> is set, the bearer is read from the token storage of the
    /// component's own scope and set on the request, the way <c>AuthenticatedServiceBase</c> and
    /// <c>ApiUserPreferenceWriter</c> do: <c>IHttpClientFactory</c> builds <c>AuthDelegatingHandler</c>
    /// in a DI scope of its own, which on a Blazor Server circuit is not the circuit's, so left to the
    /// handler the download could go out anonymous. The handler leaves an existing
    /// <c>Authorization</c> header alone and is told which storage owns the token, so a 401 still
    /// renews (or ends) the session this page holds.
    /// </summary>
    /// <returns>
    /// The payload, or <see langword="null"/> when it is larger than <see cref="MaxBytes"/> (refused
    /// from <c>Content-Length</c> before any body byte is read, or while a chunked body is copied).
    /// </returns>
    private async Task<byte[]?> FetchAsync()
    {
        using var client = HttpClientFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(RelativeApiPath, UriKind.Relative));

        var tokenStorage = RequiresAuthentication ? Services.GetService<ITokenStorageService>() : null;
        if (tokenStorage is not null)
        {
            var token = await tokenStorage.GetAccessTokenAsync();
            if (!string.IsNullOrWhiteSpace(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                AuthDelegatingHandler.TrackTokenOwner(token, tokenStorage);
            }
        }

        // Headers first, so the size cap runs before the body is buffered (the default completion
        // option reads the whole body inside SendAsync).
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxBytes)
        {
            return null;
        }

        var body = await response.Content.ReadAsStreamAsync();
        await using (body)
        {
            return await ReadCappedAsync(body, MaxBytes);
        }
    }

    /// <summary>
    /// Copies <paramref name="body"/> into memory, giving up as soon as it passes
    /// <paramref name="maxBytes"/>. Covers a chunked body (no <c>Content-Length</c>) and a length
    /// header that understates the body.
    /// </summary>
    /// <returns>The bytes, or <see langword="null"/> when the body is over the cap.</returns>
    private static async Task<byte[]?> ReadCappedAsync(Stream body, long maxBytes)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read));
        }

        return buffer.ToArray();
    }

    private void WarnDownloadFailed() => Toast.Warning(FailureMessage ?? L["Snackbar.DownloadFailed"].Value);
}
