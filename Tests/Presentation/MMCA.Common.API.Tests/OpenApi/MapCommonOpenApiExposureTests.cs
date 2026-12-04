using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Startup;
using MMCA.Common.API.Startup.Endpoints;

namespace MMCA.Common.API.Tests.OpenApi;

/// <summary>
/// Where <c>MapCommonOpenApi()</c> serves <c>/openapi/v1.json</c>: in Development, and in any other
/// environment only when <c>OpenApi:ExposeOutsideDevelopment</c> is <see langword="true"/> (default
/// <see langword="false"/>). Production and Staging answer 404 without the switch.
/// </summary>
public sealed class MapCommonOpenApiExposureTests
{
    private const string SwitchKey = "OpenApi:ExposeOutsideDevelopment";

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task OutsideDevelopment_WithoutTheSwitch_Answers404(string environmentName)
    {
        using HttpResponseMessage response = await GetDocumentAsync(environmentName, switchValue: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task OutsideDevelopment_WithTheSwitchFalse_Answers404(string environmentName)
    {
        using HttpResponseMessage response = await GetDocumentAsync(environmentName, switchValue: "false");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task InDevelopment_ServesTheDocument()
    {
        using HttpResponseMessage response = await GetDocumentAsync(Environments.Development, switchValue: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("\"openapi\"");
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task OutsideDevelopment_WithTheSwitchOn_ServesTheDocument(string environmentName)
    {
        using HttpResponseMessage response = await GetDocumentAsync(environmentName, switchValue: "true");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("\"openapi\"");
    }

    private static async Task<HttpResponseMessage> GetDocumentAsync(string environmentName, string? switchValue)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environmentName });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        if (switchValue is not null)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [SwitchKey] = switchValue,
            });
        }

        builder.Services.AddControllers();
        builder.Services.AddCommonApiVersioning();
        builder.Services.AddOpenApi();
        builder.Services.AddCommonOpenApi();

        await using WebApplication app = builder.Build();
        app.MapCommonOpenApi();
        await app.StartAsync(TestContext.Current.CancellationToken);

        using HttpClient client = app.GetTestClient();
        HttpResponseMessage response = await client.GetAsync(
            new Uri("/openapi/v1.json", UriKind.Relative),
            TestContext.Current.CancellationToken);
        await response.Content.LoadIntoBufferAsync(TestContext.Current.CancellationToken);
        return response;
    }
}
