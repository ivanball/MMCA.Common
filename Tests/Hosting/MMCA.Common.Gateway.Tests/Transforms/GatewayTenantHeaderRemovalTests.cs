using System.Collections.Concurrent;
using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace MMCA.Common.Gateway.Tests.Transforms;

/// <summary>
/// Pins the tenant-header removal end to end: a request proxied by a gateway composed with
/// <c>AddMmcaGateway</c> reaches the destination without the tenant header a client sent, under the
/// default name and under a configured <c>Tenancy:HeaderName</c>, while every other header still
/// arrives; and <c>MmcaGateway:ForwardTenantHeader</c> restores forwarding for a deployment whose
/// trusted edge owns the header. Same throwaway-Kestrel harness as <see cref="GatewayBypassHeaderRemovalTests"/>.
/// </summary>
public sealed class GatewayTenantHeaderRemovalTests
{
    private const string RoutePath = "/catalog/items";

    [Fact]
    public async Task ProxiedRequest_DoesNotCarryTheTenantHeader_UnderTheDefaultName()
    {
        var destination = new RecordingDestination();
        await using var app = await StartGatewayAsync(destination, configuration: []);

        var status = await ProxyAsync(app, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Tenant-Id"] = "another-tenant",
            ["X-Unrelated"] = "kept",
        });

        status.Should().Be(HttpStatusCode.OK);
        var received = destination.Requests.Should().ContainSingle().Which;
        received.Should().NotContainKey("X-Tenant-Id", "a tenant a client named itself must never reach a service that trusts the header");
        received.Should().ContainKey("X-Unrelated", "control: ordinary request headers are still forwarded");
    }

    [Fact]
    public async Task ProxiedRequest_DoesNotCarryTheTenantHeader_UnderTheConfiguredName()
    {
        var destination = new RecordingDestination();
        await using var app = await StartGatewayAsync(destination, configuration: new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Tenancy:HeaderName"] = "X-Org",
        });

        var status = await ProxyAsync(app, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Org"] = "another-tenant",
            ["X-Unrelated"] = "kept",
        });

        status.Should().Be(HttpStatusCode.OK);
        var received = destination.Requests.Should().ContainSingle().Which;
        received.Should().NotContainKey("X-Org");
        received.Should().ContainKey("X-Unrelated");
    }

    [Fact]
    public async Task ProxiedRequest_CarriesTheTenantHeader_WhenForwardingIsOptedIn()
    {
        var destination = new RecordingDestination();
        await using var app = await StartGatewayAsync(destination, configuration: new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["MmcaGateway:ForwardTenantHeader"] = "true",
        });

        var status = await ProxyAsync(app, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Tenant-Id"] = "edge-set-tenant",
        });

        status.Should().Be(HttpStatusCode.OK);
        destination.Requests.Should().ContainSingle()
            .Which.Should().ContainKey("X-Tenant-Id")
            .WhoseValue.Should().Be("edge-set-tenant");
    }

    private static async Task<WebApplication> StartGatewayAsync(
        RecordingDestination destination,
        Dictionary<string, string?> configuration)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(configuration);

        // Registered before AddReverseProxy, whose own factory registration is a TryAdd.
        builder.Services.AddSingleton<IForwarderHttpClientFactory>(destination);
        builder.Services.AddReverseProxy()
            .AddMmcaGateway(builder.Configuration)
            .LoadFromMemory(
                [
                    new RouteConfig
                    {
                        RouteId = "catalog",
                        ClusterId = "catalog",
                        Match = new RouteMatch { Path = "/catalog/{**rest}" },
                    },
                ],
                [
                    new ClusterConfig
                    {
                        ClusterId = "catalog",
                        Destinations = new Dictionary<string, DestinationConfig>(StringComparer.Ordinal)
                        {
                            ["d1"] = new DestinationConfig { Address = "http://catalog.internal/" },
                        },
                    },
                ]);

        var app = builder.Build();
        app.MapReverseProxy();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static async Task<HttpStatusCode> ProxyAsync(WebApplication app, Dictionary<string, string> headers)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(RoutePath, UriKind.Relative));
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    /// <summary>The destination: records the headers of every request it receives and answers 200.</summary>
    private sealed class RecordingDestination : IForwarderHttpClientFactory
    {
        private readonly ConcurrentQueue<Dictionary<string, string>> _requests = new();

        public IReadOnlyList<Dictionary<string, string>> Requests => [.. _requests];

        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) =>
            new(new RecordingHandler(_requests), disposeHandler: true);

        private sealed class RecordingHandler(ConcurrentQueue<Dictionary<string, string>> requests) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri?.AbsolutePath == RoutePath)
                {
                    requests.Enqueue(request.Headers.ToDictionary(
                        header => header.Key,
                        header => string.Join(',', header.Value),
                        StringComparer.OrdinalIgnoreCase));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
            }
        }
    }
}
