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
/// Pins <c>AddTenantFromBrowserHost(configuration)</c> and <see cref="BrowserHostTenantSettings"/>:
/// the settings bind from the <c>BrowserHostTenants</c> section (header name defaulting to
/// <c>X-Tenant-Id</c>), the host fails to START, naming the configuration key, when <c>Hosts</c> is
/// empty, a host name or tenant identifier is blank, or <c>HeaderName</c> is blank; a valid section
/// starts; and chaining the call onto a client puts the handler in that client's pipeline (and no
/// other client's), with <c>IHttpContextAccessor</c> registered.
/// </summary>
public sealed class BrowserHostTenantRegistrationTests
{
    private const string ClientName = "TenantApiClient";
    private static readonly Uri ApiUri = new("https://api.internal.example.com/Tickets");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // -- Binding --
    [Fact]
    public async Task Binding_ReadsTheBrowserHostTenantsSection()
    {
        await using var provider = BuildProvider(Config(new()
        {
            ["BrowserHostTenants:HeaderName"] = "X-Organization",
            ["BrowserHostTenants:Hosts:acme.example.com"] = "acme",
            ["BrowserHostTenants:Hosts:globex.example.com"] = "globex",
        }));

        var settings = provider.GetRequiredService<IOptions<BrowserHostTenantSettings>>().Value;

        BrowserHostTenantSettings.SectionName.Should().Be("BrowserHostTenants");
        settings.HeaderName.Should().Be("X-Organization");
        settings.Hosts.Should().HaveCount(2);
        settings.Hosts["acme.example.com"].Should().Be("acme");
        settings.Hosts["globex.example.com"].Should().Be("globex");
    }

    [Fact]
    public async Task Binding_WithNoHeaderName_DefaultsToXTenantId()
    {
        await using var provider = BuildProvider(Config(new()
        {
            ["BrowserHostTenants:Hosts:acme.example.com"] = "acme",
        }));

        provider.GetRequiredService<IOptions<BrowserHostTenantSettings>>().Value.HeaderName.Should().Be("X-Tenant-Id");
    }

    [Fact]
    public async Task Binding_BoundHostMap_IgnoresCase()
    {
        await using var provider = BuildProvider(Config(new()
        {
            ["BrowserHostTenants:Hosts:Acme.Example.com"] = "acme",
        }));

        var hosts = provider.GetRequiredService<IOptions<BrowserHostTenantSettings>>().Value.Hosts;

        hosts.TryGetValue("acme.example.COM", out var tenant).Should().BeTrue("host names are compared without regard to case");
        tenant.Should().Be("acme");
    }

    // -- Startup validation --
    [Fact]
    public async Task Startup_ValidSection_Starts()
    {
        using var host = BuildHost(Config(new()
        {
            ["BrowserHostTenants:Hosts:acme.example.com"] = "acme",
            ["BrowserHostTenants:Hosts:globex.example.com"] = "globex",
        }));

        var start = () => host.StartAsync(Ct);

        await start.Should().NotThrowAsync();
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task Startup_NoSectionAtAll_FailsNamingHosts()
    {
        using var host = BuildHost(Config(new()));

        var start = () => host.StartAsync(Ct);

        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain("BrowserHostTenants:Hosts");
    }

    [Fact]
    public async Task Startup_EmptyHosts_FailsNamingHosts()
    {
        using var host = BuildHost(Config(new()
        {
            ["BrowserHostTenants:HeaderName"] = "X-Tenant-Id",
        }));

        var start = () => host.StartAsync(Ct);

        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain("BrowserHostTenants:Hosts");
    }

    [Fact]
    public async Task Startup_BlankHostName_FailsNamingHosts()
    {
        using var host = BuildHost(Config(new()
        {
            ["BrowserHostTenants:Hosts:acme.example.com"] = "acme",
            ["BrowserHostTenants:Hosts:   "] = "globex",
        }));

        var start = () => host.StartAsync(Ct);

        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain("BrowserHostTenants:Hosts");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Startup_BlankTenantIdentifier_FailsNamingTheKey(string tenant)
    {
        using var host = BuildHost(Config(new()
        {
            ["BrowserHostTenants:Hosts:globex.example.com"] = "globex",
            ["BrowserHostTenants:Hosts:acme.example.com"] = tenant,
        }));

        var start = () => host.StartAsync(Ct);

        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain("BrowserHostTenants:Hosts").And.Contain("acme.example.com");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Startup_BlankHeaderName_FailsNamingTheKey(string headerName)
    {
        using var host = BuildHost(Config(new()
        {
            ["BrowserHostTenants:HeaderName"] = headerName,
            ["BrowserHostTenants:Hosts:acme.example.com"] = "acme",
        }));

        var start = () => host.StartAsync(Ct);

        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain("BrowserHostTenants:HeaderName");
    }

    // -- The client pipeline --
    [Fact]
    public async Task Registration_RegistersTheHttpContextAccessor()
    {
        await using var provider = BuildProvider(ValidConfig());

        provider.GetService<IHttpContextAccessor>().Should().NotBeNull();
    }

    [Fact]
    public async Task Registration_AddsTheHandlerToTheClientItIsChainedOnto()
    {
        var inner = new CapturingHandler();
        await using var provider = BuildProvider(ValidConfig(), inner);
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = Visitor("ACME.example.com", 8443);

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);
        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.GetValues("X-Tenant-Id").Should().ContainSingle().Which.Should().Be("acme");
    }

    [Fact]
    public async Task Registration_ConfiguredHeaderName_IsTheOneSent()
    {
        var inner = new CapturingHandler();
        await using var provider = BuildProvider(
            Config(new()
            {
                ["BrowserHostTenants:HeaderName"] = "X-Organization",
                ["BrowserHostTenants:Hosts:globex.example.com"] = "globex",
            }),
            inner);
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = Visitor("globex.example.com");

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);
        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.GetValues("X-Organization").Should().ContainSingle().Which.Should().Be("globex");
        inner.LastRequest.Headers.Contains("X-Tenant-Id").Should().BeFalse();
    }

    [Fact]
    public async Task Registration_DefaultRequestHeaderTenant_NeverReachesTheWire()
    {
        var inner = new CapturingHandler();
        await using var provider = BuildProvider(ValidConfig(), inner);
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = null;

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Tenant-Id", "globex");
        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.Contains("X-Tenant-Id").Should().BeFalse();
    }

    [Fact]
    public async Task Registration_LeavesOtherClientsUntouched()
    {
        var inner = new CapturingHandler();
        var services = new ServiceCollection();
        services.AddHttpClient(ClientName).AddTenantFromBrowserHost(ValidConfig());
        services.AddHttpClient("OtherClient").ConfigurePrimaryHttpMessageHandler(() => inner);
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = Visitor("acme.example.com");

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("OtherClient");
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUri);
        request.Headers.TryAddWithoutValidation("X-Tenant-Id", "set-by-the-caller");
        await client.SendAsync(request, Ct);

        inner.LastRequest!.Headers.GetValues("X-Tenant-Id").Should().ContainSingle()
            .Which.Should().Be("set-by-the-caller", "the handler is only on the client the call was chained onto");
    }

    // -- Helpers --
    private static IConfiguration ValidConfig() => Config(new()
    {
        ["BrowserHostTenants:Hosts:acme.example.com"] = "acme",
        ["BrowserHostTenants:Hosts:globex.example.com"] = "globex",
    });

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static ServiceProvider BuildProvider(IConfiguration configuration, CapturingHandler? inner = null)
    {
        var services = new ServiceCollection();
        var builder = services.AddHttpClient(ClientName).AddTenantFromBrowserHost(configuration);
        if (inner is not null)
        {
            builder.ConfigurePrimaryHttpMessageHandler(() => inner);
        }

        return services.BuildServiceProvider();
    }

    private static IHost BuildHost(IConfiguration configuration) =>
        new HostBuilder()
            .ConfigureServices(services => services.AddHttpClient(ClientName).AddTenantFromBrowserHost(configuration))
            .Build();

    private static DefaultHttpContext Visitor(string host, int? port = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = port is null ? new HostString(host) : new HostString(host, port.Value);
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
