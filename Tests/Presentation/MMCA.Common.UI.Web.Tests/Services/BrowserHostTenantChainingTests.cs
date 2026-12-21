using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Web.Services;

namespace MMCA.Common.UI.Web.Tests.Services;

/// <summary>
/// Pins that <c>AddTenantFromBrowserHost(configuration)</c> binds the <c>"BrowserHostTenants"</c>
/// section once however many clients it is chained onto: a host that names the tenant on three
/// clients from one valid section keeps one entry per configured host, starts, and every client
/// carries the right tenant.
/// </summary>
public sealed class BrowserHostTenantChainingTests
{
    private static readonly string[] ClientNames = ["TicketsApi", "CustomersApi", "ReportsApi"];
    private static readonly Uri ApiUri = new("https://api.internal.example.com/Tickets");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void ChainedOntoThreeClients_BindsEachConfiguredHostOnce()
    {
        using var host = BuildHost(ValidConfig(), new CapturingHandler());

        var settings = host.Services.GetRequiredService<IOptions<BrowserHostTenantSettings>>().Value;

        settings.Hosts.Select(e => (e.Host, e.Tenant)).Should().Equal(
            [("acme.example.com", "acme"), ("globex.example.com", "globex")],
            "the section is the same however many clients the call is chained onto");
    }

    [Fact]
    public async Task ChainedOntoThreeClients_HostStarts_AndEachClientSendsTheVisitorsTenant()
    {
        var inner = new CapturingHandler();
        using var host = BuildHost(ValidConfig(), inner);

        await host.StartAsync(Ct);

        var accessor = host.Services.GetRequiredService<IHttpContextAccessor>();
        var factory = host.Services.GetRequiredService<IHttpClientFactory>();
        accessor.HttpContext = Visitor("globex.example.com");
        foreach (var name in ClientNames)
        {
            using var client = factory.CreateClient(name);
            await client.GetAsync(ApiUri, Ct);
            inner.LastRequest!.Headers.GetValues("X-Tenant-Id").Should().ContainSingle().Which.Should().Be("globex");
        }

        await host.StopAsync(Ct);
    }

    private static IConfiguration ValidConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
            ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
            ["BrowserHostTenants:Hosts:1:Host"] = "globex.example.com",
            ["BrowserHostTenants:Hosts:1:Tenant"] = "globex",
        })
        .Build();

    private static IHost BuildHost(IConfiguration configuration, CapturingHandler inner) =>
        new HostBuilder()
            .ConfigureServices(services =>
            {
                foreach (var name in ClientNames)
                {
                    services.AddHttpClient(name)
                        .AddTenantFromBrowserHost(configuration)
                        .ConfigurePrimaryHttpMessageHandler(() => inner);
                }
            })
            .Build();

    private static DefaultHttpContext Visitor(string host)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        return context;
    }

    /// <summary>Stub primary handler that records the request the pipeline produced.</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request });
        }
    }
}
