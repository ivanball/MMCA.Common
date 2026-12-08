using System.Threading.RateLimiting;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.RateLimiting;

namespace MMCA.Common.Gateway.Tests.RateLimiting;

/// <summary>
/// Run 22 U-23 (D12): a throttled top-level navigation to an external sign-in route (the challenge or
/// the callback) lands on the login page with the throttled code instead of the browser's raw 429 page.
/// The linked <c>RetryAfterRejection</c> source is the <c>OnRejected</c> every MMCA limiter installs
/// (API, Aspire edge, UI.Web and this Gateway), so one test set covers all four. Every other rejection
/// keeps the 429 and its <c>Retry-After</c>.
/// </summary>
public sealed class OAuthNavigationRejectionTests
{
    private const string ThrottledLogin = "/login?error=oauth_throttled";

    [Theory]
    [InlineData("/auth/oauth/google", "navigate", "document")]
    [InlineData("/auth/oauth/google", "navigate", null)]
    [InlineData("/auth/oauth/google", null, "document")]
    [InlineData("/Auth/OAuth/complete", "navigate", "document")]
    [InlineData("/api/auth/oauth/github", "navigate", "document")]
    [InlineData("/signin-google", "navigate", "document")]
    public async Task ATopLevelNavigationToASignInRoute_RedirectsToTheLoginPage(string path, string? mode, string? destination)
    {
        var context = Rejected(path, mode, destination);
        var isSignInRoute = !path.StartsWith("/signin-", StringComparison.Ordinal);

        await Reject(context);

        if (isSignInRoute)
        {
            context.Response.StatusCode.Should().Be(StatusCodes.Status302Found);
            context.Response.Headers.Location.ToString().Should().Be(ThrottledLogin);
        }
        else
        {
            context.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests, "only /auth/oauth routes are rerouted");
        }

        context.Response.Headers.RetryAfter.ToString().Should().Be("30");
    }

    [Fact]
    public async Task ANavigationWithoutFetchMetadata_IsJudgedByItsAcceptHeader()
    {
        var html = Rejected("/auth/oauth/google", mode: null, destination: null);
        html.Request.Headers.Accept = "text/html,application/xhtml+xml";
        var json = Rejected("/auth/oauth/google", mode: null, destination: null);
        json.Request.Headers.Accept = "application/json";

        await Reject(html);
        await Reject(json);

        html.Response.Headers.Location.ToString().Should().Be(ThrottledLogin);
        json.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        json.Response.Headers.Location.ToString().Should().BeEmpty();
    }

    [Theory]
    [InlineData("GET", "cors", "empty")]
    [InlineData("GET", "navigate", "iframe")]
    [InlineData("POST", "navigate", "document")]
    public async Task AFetchAFrameOrANonGet_KeepsThe429(string method, string mode, string destination)
    {
        var context = Rejected("/auth/oauth/exchange", mode, destination);
        context.Request.Method = method;

        await Reject(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        context.Response.Headers.Location.ToString().Should().BeEmpty();
        context.Response.Headers.RetryAfter.ToString().Should().Be("30");
    }

    [Fact]
    public async Task AConfiguredUIBaseUrl_IsTheRedirectOrigin()
    {
        var context = Rejected("/auth/oauth/google", "navigate", "document");
        context.RequestServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { ["OAuth:UIBaseUrl"] = "https://app.example.com/" })
                .Build())
            .BuildServiceProvider();

        await Reject(context);

        context.Response.Headers.Location.ToString().Should().Be("https://app.example.com" + ThrottledLogin);
    }

    private static DefaultHttpContext Rejected(string path, string? mode, string? destination)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        if (mode is not null)
        {
            context.Request.Headers["Sec-Fetch-Mode"] = mode;
        }

        if (destination is not null)
        {
            context.Request.Headers["Sec-Fetch-Dest"] = destination;
        }

        // The rate-limiting middleware sets the rejection status before it calls OnRejected.
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        return context;
    }

    private static async Task Reject(HttpContext context)
    {
        using var lease = new HintedLease(TimeSpan.FromSeconds(30));
        await RetryAfterRejection.WithRetryAfterHeader(previous: null)(
            new OnRejectedContext { HttpContext = context, Lease = lease }, CancellationToken.None);
    }

    private sealed class HintedLease(TimeSpan retryAfter) : RateLimitLease
    {
        public override bool IsAcquired => false;

        public override IEnumerable<string> MetadataNames => [MetadataName.RetryAfter.Name];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = retryAfter;
            return string.Equals(metadataName, MetadataName.RetryAfter.Name, StringComparison.Ordinal);
        }
    }
}
