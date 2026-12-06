using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using MMCA.Common.UI.Common.Settings;

namespace MMCA.Common.UI.Tests.Common.Settings;

/// <summary>
/// The browser-reachable API base: the same-origin proxy, then the public WebAssembly endpoint, then
/// the API endpoint, skipping blank values (the precedence the Store's product-image links used).
/// </summary>
public sealed class ApiSettingsTests
{
    [Theory]
    [InlineData("https://shop.test/api/", "https://gateway.public.test/", "http://mmca-prod-gateway/", "https://shop.test/api/")]
    [InlineData(null, "https://gateway.public.test/", "http://mmca-prod-gateway/", "https://gateway.public.test/")]
    [InlineData(" ", "", "https://gateway.test/", "https://gateway.test/")]
    [InlineData(null, null, "https://gateway.test/", "https://gateway.test/")]
    [InlineData(null, null, null, null)]
    [InlineData("", " ", "", null)]
    public void BrowserApiEndpoint_TakesTheFirstNonBlankInPrecedenceOrder(
        string? sameOrigin, string? wasm, string? api, string? expected)
    {
        var settings = new ApiSettings
        {
            SameOriginApiEndpoint = sameOrigin,
            WasmApiEndpoint = wasm,
            ApiEndpoint = api,
        };

        settings.BrowserApiEndpoint.Should().Be(expected);
    }

    [Fact]
    public void BrowserApiEndpoint_IsComputedFromBoundConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Api:ApiEndpoint"] = "http://internal-gateway/",
                ["Api:WasmApiEndpoint"] = "https://gateway.public.test/",
                ["Api:BrowserApiEndpoint"] = "https://ignored.test/",
            })
            .Build();

        var settings = configuration.GetSection(ApiSettings.SectionName).Get<ApiSettings>()!;

        settings.BrowserApiEndpoint.Should().Be("https://gateway.public.test/", "a get-only computed property is never bound");
    }
}
