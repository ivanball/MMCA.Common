using System.Globalization;

namespace MMCA.Common.Testing.E2E.Infrastructure;

/// <summary>
/// Environment-variable-driven configuration for E2E tests.
/// Each downstream project sets the <c>Default*</c> properties (via <c>[ModuleInitializer]</c>)
/// to provide app-specific defaults (e.g. admin email). Environment variables always take precedence.
/// <para>
/// The millisecond settings are parsed with the invariant culture (so <c>30,000</c> is 30000 under
/// every machine culture), and a value that is not a finite number at or above its minimum (1 for
/// the timeouts, where Playwright reads 0 as "no timeout"; 0 for slow-mo) falls back to the default.
/// </para>
/// </summary>
public static class E2ETestConfiguration
{
    public static string DefaultBaseUrl { get; set; } = "https://localhost:7108";

    public static string BaseUrl =>
        Environment.GetEnvironmentVariable("E2E_BASE_URL") ?? DefaultBaseUrl;

    /// <summary>
    /// The API entry point (a Gateway, or the host itself when it serves the API) from
    /// <c>E2E_API_BASE_URL</c>, without a trailing slash, or null when unset. A journey that can read
    /// the backend's own answer uses it (the account-deletion journey asks the sign-in endpoint
    /// whether the deleted account is refused) and falls back to the UI alone without it.
    /// </summary>
    public static string? ApiBaseUrl =>
        Environment.GetEnvironmentVariable("E2E_API_BASE_URL") is { Length: > 0 } url ? url.TrimEnd('/') : null;

    public static bool Headless =>
        !string.Equals(Environment.GetEnvironmentVariable("E2E_HEADLESS"), "false", StringComparison.OrdinalIgnoreCase);

    public static float DefaultTimeout =>
        ParseMilliseconds(Environment.GetEnvironmentVariable("E2E_TIMEOUT"), fallback: 30_000, minimum: 1);

    /// <summary>
    /// Timeout (ms) for the post-auth wait in <c>LoginAsync</c>/<c>RegisterNewUserAsync</c> — the slowest
    /// E2E step (full auth round-trip + forceLoad reload + re-render). On a contended CI runner the login
    /// can spike past the general <see cref="DefaultTimeout"/>, so it's tunable independently via
    /// <c>E2E_AUTH_TIMEOUT</c>; otherwise it inherits <see cref="DefaultTimeout"/>.
    /// </summary>
    public static float AuthTimeout =>
        ParseMilliseconds(Environment.GetEnvironmentVariable("E2E_AUTH_TIMEOUT"), fallback: DefaultTimeout, minimum: 1);

    /// <summary>
    /// Extra grace window (ms) the post-auth wait gives the success signal (the logout button) to appear
    /// AFTER a transient error alert flashed during the success-path <c>forceLoad</c> navigation (Blazor
    /// Server-interactive, before WASM hydrates: the backend auth succeeds but the UI briefly shows the
    /// generic error alert). Only a <b>persistent</b> error — no logout button within this window — is a
    /// real failure. This de-flakes the register/login success-detection race (the TD-06/07 cluster)
    /// without forcing WASM (which broke login). Tunable via <c>E2E_AUTH_GRACE</c>.
    /// </summary>
    public static float AuthGraceTimeout =>
        ParseMilliseconds(Environment.GetEnvironmentVariable("E2E_AUTH_GRACE"), fallback: 15_000, minimum: 1);

    /// <summary>
    /// Slows down each Playwright action by this many milliseconds. Useful for watching tests visually.
    /// Set E2E_SLOWMO=1000 for a 1-second delay between actions.
    /// </summary>
    public static float SlowMo =>
        ParseMilliseconds(Environment.GetEnvironmentVariable("E2E_SLOWMO"), fallback: 0, minimum: 0);

    /// <summary>
    /// Which Playwright browser engine to launch: <c>chromium</c> (default), <c>firefox</c>, or
    /// <c>webkit</c>. Set <c>E2E_BROWSER=firefox</c> to exercise the cross-browser support matrix;
    /// CI runs the suite once per engine. Unknown values fall back to Chromium.
    /// </summary>
    public static string Browser =>
        Environment.GetEnvironmentVariable("E2E_BROWSER") ?? "chromium";

    /// <summary>
    /// When set to a file path, captures a Playwright trace (full network log, DOM snapshots, console)
    /// for each test and writes it there on teardown. When it names an existing directory (or ends in
    /// a path separator) each test is still traced, but a trace is written, named by the test, only
    /// for a test that failed. View it with
    /// <c>playwright show-trace &lt;path&gt;</c>. Unlike DevTools or slow-mo, the trace records at full
    /// speed, so it can inspect timing-sensitive failures that slowing down would mask. Set
    /// E2E_TRACE=C:\temp\trace.zip (run a single test so it isn't overwritten).
    /// </summary>
    public static string? TracePath =>
        Environment.GetEnvironmentVariable("E2E_TRACE") is { Length: > 0 } path ? path : null;

    private static float ParseMilliseconds(string? raw, float fallback, float minimum) =>
        float.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var value)
            && float.IsFinite(value)
            && value >= minimum
                ? value
                : fallback;

    public static class AdminCredentials
    {
        public static string DefaultEmail { get; set; } = "admin@localhost";
        public static string DefaultPassword { get; set; } = "Admin123!";

        public static string Email =>
            Environment.GetEnvironmentVariable("E2E_ADMIN_EMAIL") ?? DefaultEmail;

        public static string Password =>
            Environment.GetEnvironmentVariable("E2E_ADMIN_PASSWORD") ?? DefaultPassword;
    }

    public static class UserCredentials
    {
        public static string DefaultEmail { get; set; } = "user@localhost";
        public static string DefaultPassword { get; set; } = "User123!";

        public static string Email =>
            Environment.GetEnvironmentVariable("E2E_CUSTOMER_EMAIL") ?? DefaultEmail;

        public static string Password =>
            Environment.GetEnvironmentVariable("E2E_CUSTOMER_PASSWORD") ?? DefaultPassword;
    }
}
