using AwesomeAssertions;
using Microsoft.AspNetCore.Routing;
using MMCA.Common.UI.Web.ApiPassThrough;

namespace MMCA.Common.UI.Web.Tests.ApiPassThrough;

/// <summary>
/// The trusted-caller secret on both mappings: sent in the configured header when it is configured, so
/// the API counts the visitor instead of the website, and never taken from the caller, configured or not.
/// </summary>
public sealed class PassThroughTrustedCallerTests
{
    private const string NoticePath = "/notices/payments";
    private const string CallbackPath = "/signin-google";
    private const string DefaultHeader = "X-Internal-Caller-Key";
    private const string CustomHeader = "X-Shop-Caller";
    private const string Secret = "0123456789abcdef0123456789abcdef-shared";
    private const string Forged = "ffffffffffffffffffffffffffffffff-forged";

    public static TheoryData<string> Mappings => [NoticePath, CallbackPath];

    [Theory]
    [MemberData(nameof(Mappings))]
    public async Task AConfiguredSecret_IsSentInItsHeader_AndReplacesWhatTheCallerSent(string path)
    {
        await using var site = await PassThroughSite.StartAsync(Map, Configured(headerName: null));

        var received = await SendAsync(site, path, DefaultHeader);

        received.Header(DefaultHeader).Should().Be(Secret);
    }

    [Theory]
    [MemberData(nameof(Mappings))]
    public async Task AConfiguredHeaderName_IsTheOneTheSecretTravelsIn(string path)
    {
        await using var site = await PassThroughSite.StartAsync(Map, Configured(CustomHeader));

        var received = await SendAsync(site, path, CustomHeader);

        received.Header(CustomHeader).Should().Be(Secret);
        received.Header(DefaultHeader).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Mappings))]
    public async Task WithNoSecretConfigured_TheCallersValueIsRemoved(string path)
    {
        await using var site = await PassThroughSite.StartAsync(Map);

        var received = await SendAsync(site, path, DefaultHeader);

        received.Header(DefaultHeader).Should().BeNull("a caller must not be able to claim the trusted treatment");
    }

    // "In every case": also when the mapping itself names the header.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANoticeThatNamesTheHeader_StillNeverCarriesTheCallersValue(bool configured)
    {
        await using var site = await PassThroughSite.StartAsync(
            endpoints => endpoints.MapProviderNotice(NoticePath, "/webhooks/payments", [DefaultHeader]),
            configured ? Configured(headerName: null) : null);

        var received = await SendAsync(site, NoticePath, DefaultHeader);

        received.Header(DefaultHeader).Should().Be(configured ? Secret : null);
    }

    private static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapProviderNotice(NoticePath, "/webhooks/payments", ["Stripe-Signature"]);
        endpoints.MapSignInCallback(CallbackPath);
    }

    private static Dictionary<string, string?> Configured(string? headerName)
    {
        var configuration = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["GatewayRateLimiting:TrustedCallerSecret"] = Secret,
        };
        if (headerName is not null)
        {
            configuration["GatewayRateLimiting:TrustedCallerHeaderName"] = headerName;
        }

        return configuration;
    }

    /// <summary>Calls the mapping with a forged value in <paramref name="header"/> and returns what the API received.</summary>
    private static async Task<ReceivedRequest> SendAsync(PassThroughSite site, string path, string header)
    {
        using var request = path == NoticePath
            ? PassThroughSite.Request(HttpMethod.Post, path, new ByteArrayContent([1, 2, 3]))
            : PassThroughSite.Request(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation(header, Forged);

        using var response = await site.SendAsync(request);

        return site.Api.Received.Should().ContainSingle().Subject;
    }
}
