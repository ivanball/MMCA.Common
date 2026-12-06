using System.ComponentModel.DataAnnotations;

namespace MMCA.Common.UI.Common.Settings;

/// <summary>
/// Strongly-typed options bound to the <c>"Api"</c> configuration section.
/// Its data annotations are validated at startup (<c>ValidateOnStart</c>) by the source-generated
/// <c>ApiSettingsValidator</c>, to fail fast when the endpoint is missing.
/// </summary>
public sealed class ApiSettings
{
    /// <summary>Configuration section name used for binding.</summary>
    public static readonly string SectionName = "Api";

    /// <summary>Base URL of the WebAPI (e.g., <c>https://localhost:6001</c>).</summary>
    [Required]
    public string? ApiEndpoint { get; init; }

    /// <summary>
    /// API endpoint served to the WebAssembly client via <c>/client-config</c>.
    /// When set, allows the server to use an internal URL for <see cref="ApiEndpoint"/>
    /// (faster, avoids public DNS) while the browser uses this external URL.
    /// Falls back to <see cref="ApiEndpoint"/> when <see langword="null"/>.
    /// </summary>
    public string? WasmApiEndpoint { get; init; }

    /// <summary>
    /// Absolute base URL of the UI host's same-origin API proxy (for example
    /// <c>https://app.example.com/api/</c>), set only on a WebAssembly client whose Server host opted
    /// in with <c>AddCommonSameOriginApiProxy</c>. The host serves it as an origin-relative path in
    /// <c>/client-config</c> and <c>MmcaClientConfigBootstrap.LoadAsync</c> resolves it against the
    /// app's base address. When set, the <c>"APIClient"</c> and the notification hub target this
    /// address instead of <see cref="ApiEndpoint"/>, send no <c>Authorization</c> header (the proxy
    /// attaches the bearer from the HttpOnly session cookie server-side) and add the proxy's CSRF
    /// header. <see cref="ApiEndpoint"/> keeps the gateway URL for full-page navigations that must
    /// reach the gateway itself (the external sign-in challenge). <see langword="null"/> everywhere
    /// else, which leaves every client exactly as it was.
    /// </summary>
    public string? SameOriginApiEndpoint { get; init; }

    /// <summary>
    /// Gets the API base a BROWSER (or a MAUI web view) can reach, for a URL the client fetches
    /// itself, such as an <c>&lt;img&gt;</c> source or a download link: the first of
    /// <see cref="SameOriginApiEndpoint"/>, <see cref="WasmApiEndpoint"/> and
    /// <see cref="ApiEndpoint"/> that is not <see langword="null"/>, empty or whitespace, or
    /// <see langword="null"/> when all three are blank.
    /// </summary>
    /// <remarks>
    /// The precedence: the same-origin proxy when the head has one, then the public endpoint served
    /// to WebAssembly clients (on a Blazor Server head <see cref="ApiEndpoint"/> may be a
    /// container-internal address no browser resolves), then <see cref="ApiEndpoint"/>, which is
    /// already browser-reachable on the WebAssembly and MAUI heads. Blank values are skipped, so an
    /// empty <c>Api:WasmApiEndpoint</c> left in configuration does not hide the endpoint after it.
    /// Get-only and computed, so configuration binding ignores it.
    /// </remarks>
    public string? BrowserApiEndpoint => FirstNonBlank(SameOriginApiEndpoint, WasmApiEndpoint, ApiEndpoint);

    /// <summary>Returns the first value that is not <see langword="null"/>, empty or whitespace.</summary>
    private static string? FirstNonBlank(params ReadOnlySpan<string?> values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}
