using System.Globalization;
using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.API.Caching;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Aspire.Warmup;
using MMCA.Common.Infrastructure;
using MMCA.Common.ServiceHost.Tests.Support;

namespace MMCA.Common.ServiceHost.Tests.Caching;

/// <summary>
/// The self-HTTP warm-up fills the entries real callers read. The warm-up calls the service on its
/// own loopback address; a caller arrives through the ingress, under the service's public or internal
/// name and with the scheme it used at the edge. A composed host on a real Kestrel port is used, so
/// forwarded headers, tenancy and output caching run in the order the framework gives them.
/// </summary>
public sealed class WarmedOutputCacheTests
{
    private const string PolicyName = "public-read";
    private const string ReadPath = "/catalogue?page=1";
    private const string TenantHeader = "X-Tenant-Id";

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public async Task AWarmedPath_IsServedFromTheCache_ToACallerWithAnotherHostName(string forwardedScheme)
    {
        await using var host = await CatalogueHost.StartAsync();
        await host.WarmUpAsync();
        var afterWarmup = host.Executions;
        afterWarmup.Should().BePositive("control: the warm-up reached the endpoint");

        var body = await host.ReadAsync("catalogue.internal", forwardedScheme);

        body.Should().StartWith("no tenant");
        host.Executions.Should().Be(afterWarmup, "the first caller must find the entry the warm-up stored");
    }

    [Fact]
    public async Task AWarmedPath_IsServedFromTheCache_ToACallerWhoseHostTheIngressForwards()
    {
        await using var host = await CatalogueHost.StartAsync();
        await host.WarmUpAsync();
        var afterWarmup = host.Executions;

        await host.ReadAsync("catalogue.internal", "https", forwardedHost: "www.example.test");

        host.Executions.Should().Be(afterWarmup, "the first caller must find the entry the warm-up stored");
    }

    // -- Controls: leaving the host out of the key must not mix what differs by tenant or by query --
    [Fact]
    public async Task TwoTenants_OnTwoHosts_NeverShareAnEntry()
    {
        await using var host = await CatalogueHost.StartAsync();

        var first = await host.ReadAsync("a.example.test", "https", tenant: "tenant-a");
        var second = await host.ReadAsync("b.example.test", "https", tenant: "tenant-b");
        var firstAgain = await host.ReadAsync("a.example.test", "https", tenant: "tenant-a");

        first.Should().StartWith("tenant-a");
        second.Should().StartWith("tenant-b");
        firstAgain.Should().Be(first, "the tenant's own entry is still served");
        host.Executions.Should().Be(2);
    }

    [Fact]
    public async Task ATenant_IsNeverServedTheEntryWarmedWithoutOne()
    {
        await using var host = await CatalogueHost.StartAsync();
        await host.WarmUpAsync();

        var withTenant = await host.ReadAsync("a.example.test", "https", tenant: "tenant-a");
        var withoutTenant = await host.ReadAsync("b.example.test", "https");

        withTenant.Should().StartWith("tenant-a");
        withoutTenant.Should().StartWith("no tenant");
    }

    [Fact]
    public async Task AnotherQuery_IsAnotherEntry()
    {
        await using var host = await CatalogueHost.StartAsync();
        await host.WarmUpAsync();
        var afterWarmup = host.Executions;

        await host.ReadAsync("catalogue.internal", "http", path: "/catalogue?page=2");

        host.Executions.Should().Be(afterWarmup + 1);
    }

    /// <summary>A composed service host with one public cached read that counts how often it runs.</summary>
    private sealed class CatalogueHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private readonly ExecutionCount _count;

        private CatalogueHost(WebApplication app, ExecutionCount count)
        {
            _app = app;
            _count = count;
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            _client = new HttpClient
            {
                BaseAddress = new Uri(address),
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
        }

        public int Executions => _count.Value;

        public static async Task<CatalogueHost> StartAsync()
        {
            var builder = ServiceHostTestHost.CreateBuilder(
                Environments.Development,
                settings =>
                {
                    settings[ServiceHostTestHost.DesignTimeKey] = "true";

                    // A closed loopback port: nothing here signs in, so no name needs to be looked up.
                    settings["Authentication:JwtBearer:Authority"] = "https://127.0.0.1:1";

                    settings["Tenancy:Enabled"] = "true";
                    settings["Tenancy:ResolutionOrder:0"] = "Header";
                    settings["Tenancy:TrustTenantHeader"] = "true";
                    settings["Tenancy:RequireTenant"] = "false";
                });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddOpenApi();
            var composed = builder.AddMmcaServiceHost(ServiceHostTestHost.Options(
                configureServices: host => host.Services.AddMultiTenancy(host.Configuration),
                configureOutputCache: options => options.AddPublicEndpointPolicy(PolicyName, TimeSpan.FromMinutes(5), "catalogue")));

            var app = builder.Build();
            var count = new ExecutionCount();
            await app.UseMmcaServiceHostAsync(composed, TestContext.Current.CancellationToken);
            app.MapGet(
                "/catalogue",
                (HttpContext context) => string.Create(CultureInfo.InvariantCulture, $"{context.RequestServices.GetRequiredService<ITenantContext>().TenantId ?? "no tenant"} #{count.Next()}"))
                .AllowAnonymous()
                .CacheOutput(PolicyName);
            await app.StartAsync(TestContext.Current.CancellationToken);
            return new CatalogueHost(app, count);
        }

        public Task WarmUpAsync() =>
            ActivatorUtilities.CreateInstance<CatalogueWarmup>(_app.Services, NullLogger.Instance)
                .ExecuteAsync(TestContext.Current.CancellationToken);

        /// <summary>Reads as a caller behind the ingress does.</summary>
        public async Task<string> ReadAsync(
            string hostName,
            string forwardedScheme,
            string? forwardedHost = null,
            string? tenant = null,
            string path = ReadPath)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative))
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.Host = hostName;
            request.Headers.Add("X-Forwarded-Proto", forwardedScheme);
            if (forwardedHost is not null)
            {
                request.Headers.Add("X-Forwarded-Host", forwardedHost);
            }

            if (tenant is not null)
            {
                request.Headers.Add(TenantHeader, tenant);
            }

            using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class ExecutionCount
    {
        private int _value;

        public int Value => Volatile.Read(ref _value);

        public int Next() => Interlocked.Increment(ref _value);
    }

    private sealed class CatalogueWarmup(
        IServer server,
        IConfiguration configuration,
        IHostEnvironment environment,
        IHostApplicationLifetime lifetime,
        ILogger logger)
        : SelfHttpWarmupTaskBase(server, configuration, environment, lifetime, logger)
    {
        public override string Name => "Catalogue";

        protected override IReadOnlyList<string> WarmupPaths => [ReadPath];
    }
}
