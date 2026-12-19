using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Web.Services;

namespace MMCA.Common.UI.Web.Tests.Services;

/// <summary>
/// Pins <c>AddTenantFromBrowserHost(configuration)</c> and <see cref="BrowserHostTenantSettings"/>
/// with <c>BrowserHostTenants:Hosts</c> as a LIST of <see cref="BrowserHostTenantEntry"/>: the list
/// binds from a JSON section, from flat indexed keys and from real environment variables
/// (<c>BrowserHostTenants__Hosts__0__Host</c>); the host fails to START, naming the configuration key
/// (with the entry index), for an empty list, a blank <c>Host</c> or <c>Tenant</c>, a host that is not
/// a bare host name, a host listed twice in different case, and a blank <c>HeaderName</c>; a valid
/// list starts and serves each host its own tenant; and chaining the call onto a client puts the
/// handler in that client's pipeline only.
/// </summary>
public sealed class BrowserHostTenantRegistrationTests
{
    private const string ClientName = "TenantApiClient";
    private static readonly Uri ApiUri = new("https://api.internal.example.com/Tickets");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // -- 1. The list shape and its binding --
    [Fact]
    public async Task Binding_JsonSection_BindsTheListInOrder()
    {
        // One concatenated string (no multi-line raw literal) to stay clear of MA0136.
        const string json =
            """{ "BrowserHostTenants": { "HeaderName": "X-Organization", "Hosts": [ """
            + """{ "Host": "acme.example.com", "Tenant": "acme" }, """
            + """{ "Host": "globex.example.com", "Tenant": "globex" } ] } }""";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        await using var provider = BuildProvider(configuration);

        var settings = provider.GetRequiredService<IOptions<BrowserHostTenantSettings>>().Value;

        settings.HeaderName.Should().Be("X-Organization");
        settings.Hosts.Select(e => (e.Host, e.Tenant)).Should().Equal(("acme.example.com", "acme"), ("globex.example.com", "globex"));
    }

    [Fact]
    public async Task Binding_FlatIndexedKeys_BindTheList()
    {
        await using var provider = BuildProvider(Config(new()
        {
            ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
            ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
            ["BrowserHostTenants:Hosts:1:Host"] = "globex.example.com",
            ["BrowserHostTenants:Hosts:1:Tenant"] = "globex",
        }));

        var settings = provider.GetRequiredService<IOptions<BrowserHostTenantSettings>>().Value;

        settings.Hosts.Select(e => (e.Host, e.Tenant)).Should().Equal(("acme.example.com", "acme"), ("globex.example.com", "globex"));
    }

    [Fact]
    public async Task Binding_EnvironmentVariables_BindTheList()
    {
        // Real process environment variables, double-underscore separated, under a prefix unique to
        // this test so no other test or host can see them.
        var prefix = "MMCATEST_" + Guid.NewGuid().ToString("N") + "_";
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [prefix + "BrowserHostTenants__Hosts__0__Host"] = "acme.example.com",
            [prefix + "BrowserHostTenants__Hosts__0__Tenant"] = "acme",
            [prefix + "BrowserHostTenants__Hosts__1__Host"] = "globex.example.com",
            [prefix + "BrowserHostTenants__Hosts__1__Tenant"] = "globex",
        };
        try
        {
            foreach (var (name, value) in variables)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            var configuration = new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build();
            using var host = BuildHost(configuration, new CapturingHandler());
            await host.StartAsync(Ct);

            var settings = host.Services.GetRequiredService<IOptions<BrowserHostTenantSettings>>().Value;
            settings.Hosts.Select(e => (e.Host, e.Tenant)).Should().Equal(("acme.example.com", "acme"), ("globex.example.com", "globex"));
            await host.StopAsync(Ct);
        }
        finally
        {
            foreach (var name in variables.Keys)
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }
    }

    [Fact]
    public async Task Binding_WithNoHeaderName_DefaultsToXTenantId()
    {
        await using var provider = BuildProvider(ValidConfig());

        provider.GetRequiredService<IOptions<BrowserHostTenantSettings>>().Value.HeaderName.Should().Be("X-Tenant-Id");
    }

    // -- 2. Startup validation, each through a real host start --
    [Fact]
    public async Task Startup_ValidListOfSeveralEntries_Starts_AndEachHostGetsItsOwnTenant()
    {
        var inner = new CapturingHandler();
        using var host = BuildHost(
            Config(new()
            {
                ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
                ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
                ["BrowserHostTenants:Hosts:1:Host"] = "globex.example.com",
                ["BrowserHostTenants:Hosts:1:Tenant"] = "globex",
                ["BrowserHostTenants:Hosts:2:Host"] = "Initech.Example.com",
                ["BrowserHostTenants:Hosts:2:Tenant"] = "initech",
            }),
            inner);

        await host.StartAsync(Ct);

        var accessor = host.Services.GetRequiredService<IHttpContextAccessor>();
        using var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);
        foreach (var (visitorHost, tenant) in new[] { ("acme.example.com", "acme"), ("GLOBEX.example.com", "globex"), ("initech.example.com", "initech") })
        {
            accessor.HttpContext = Visitor(visitorHost, 443);
            await client.GetAsync(ApiUri, Ct);
            inner.LastRequest!.Headers.GetValues("X-Tenant-Id").Should().ContainSingle().Which.Should().Be(tenant);
        }

        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task Startup_NoSectionAtAll_FailsNamingHosts()
    {
        var message = await StartupFailureAsync(new());

        message.Should().Contain("BrowserHostTenants:Hosts");
    }

    [Fact]
    public async Task Startup_EmptyList_FailsNamingHosts()
    {
        var message = await StartupFailureAsync(new() { ["BrowserHostTenants:HeaderName"] = "X-Tenant-Id" });

        message.Should().Contain("BrowserHostTenants:Hosts");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Startup_BlankHostAtIndexZero_FailsNamingTheIndexedKey(string blank)
    {
        var message = await StartupFailureAsync(new()
        {
            ["BrowserHostTenants:Hosts:0:Host"] = blank,
            ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
            ["BrowserHostTenants:Hosts:1:Host"] = "globex.example.com",
            ["BrowserHostTenants:Hosts:1:Tenant"] = "globex",
        });

        message.Should().Contain("BrowserHostTenants:Hosts:0:Host").And.NotContain("BrowserHostTenants:Hosts:1:");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Startup_BlankHostAtIndexTwo_FailsNamingTheIndexedKey(string blank)
    {
        var message = await StartupFailureAsync(new()
        {
            ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
            ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
            ["BrowserHostTenants:Hosts:1:Host"] = "globex.example.com",
            ["BrowserHostTenants:Hosts:1:Tenant"] = "globex",
            ["BrowserHostTenants:Hosts:2:Host"] = blank,
            ["BrowserHostTenants:Hosts:2:Tenant"] = "initech",
        });

        message.Should().Contain("BrowserHostTenants:Hosts:2:Host")
            .And.NotContain("BrowserHostTenants:Hosts:0:").And.NotContain("BrowserHostTenants:Hosts:1:");
    }

    [Fact]
    public async Task Startup_HostKeyMissingFromAnEntry_FailsNamingTheIndexedKey()
    {
        var message = await StartupFailureAsync(new()
        {
            ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
            ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
            ["BrowserHostTenants:Hosts:1:Tenant"] = "globex",
        });

        message.Should().Contain("BrowserHostTenants:Hosts:1:Host");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Startup_BlankTenantAtIndexOne_FailsNamingTheIndexedKey(string blank)
    {
        var message = await StartupFailureAsync(new()
        {
            ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
            ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
            ["BrowserHostTenants:Hosts:1:Host"] = "globex.example.com",
            ["BrowserHostTenants:Hosts:1:Tenant"] = blank,
        });

        message.Should().Contain("BrowserHostTenants:Hosts:1:Tenant").And.NotContain("BrowserHostTenants:Hosts:0:");
    }

    [Fact]
    public async Task Startup_BlankTenantAtIndexZero_FailsNamingTheIndexedKey()
    {
        var message = await StartupFailureAsync(new()
        {
            ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
            ["BrowserHostTenants:Hosts:0:Tenant"] = " ",
        });

        message.Should().Contain("BrowserHostTenants:Hosts:0:Tenant");
    }

    [Theory]
    [InlineData("acme.example.com:8443")]
    [InlineData("https://acme.example.com")]
    [InlineData("acme.example.com/x")]
    [InlineData("acme example.com")]
    [InlineData("acme.example.com ")]
    [InlineData("\tacme.example.com")]
    public async Task Startup_HostThatIsNotABareHostName_FailsNamingTheIndexedKey(string host)
    {
        var message = await StartupFailureAsync(new()
        {
            ["BrowserHostTenants:Hosts:0:Host"] = "globex.example.com",
            ["BrowserHostTenants:Hosts:0:Tenant"] = "globex",
            ["BrowserHostTenants:Hosts:1:Host"] = host,
            ["BrowserHostTenants:Hosts:1:Tenant"] = "acme",
        });

        message.Should().Contain("BrowserHostTenants:Hosts:1:Host").And.NotContain("BrowserHostTenants:Hosts:0:");
    }

    [Theory]
    [InlineData("ACME.example.com")]
    [InlineData("acme.example.com")]
    public async Task Startup_SameHostListedTwice_IgnoringCase_FailsNamingBothIndexes(string repeat)
    {
        var message = await StartupFailureAsync(new()
        {
            ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
            ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
            ["BrowserHostTenants:Hosts:1:Host"] = "globex.example.com",
            ["BrowserHostTenants:Hosts:1:Tenant"] = "globex",
            ["BrowserHostTenants:Hosts:2:Host"] = repeat,
            ["BrowserHostTenants:Hosts:2:Tenant"] = "acme-two",
        });

        message.Should().Contain("BrowserHostTenants:Hosts:0").And.Contain("BrowserHostTenants:Hosts:2")
            .And.NotContain("BrowserHostTenants:Hosts:1");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Startup_BlankHeaderName_FailsNamingTheKey(string headerName)
    {
        var message = await StartupFailureAsync(new()
        {
            ["BrowserHostTenants:HeaderName"] = headerName,
            ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
            ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
        });

        message.Should().Contain("BrowserHostTenants:HeaderName");
    }

    // -- 3. The client pipeline --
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
                ["BrowserHostTenants:Hosts:0:Host"] = "globex.example.com",
                ["BrowserHostTenants:Hosts:0:Tenant"] = "globex",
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
        ["BrowserHostTenants:Hosts:0:Host"] = "acme.example.com",
        ["BrowserHostTenants:Hosts:0:Tenant"] = "acme",
        ["BrowserHostTenants:Hosts:1:Host"] = "globex.example.com",
        ["BrowserHostTenants:Hosts:1:Tenant"] = "globex",
    });

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    /// <summary>Starts a real host over the configuration and returns the startup failure's message.</summary>
    private static async Task<string> StartupFailureAsync(Dictionary<string, string?> values)
    {
        using var host = BuildHost(Config(values));

        var start = () => host.StartAsync(Ct);

        return (await start.Should().ThrowAsync<OptionsValidationException>()).Which.Message;
    }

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

    private static IHost BuildHost(IConfiguration configuration, CapturingHandler? inner = null) =>
        new HostBuilder()
            .ConfigureServices(services =>
            {
                var builder = services.AddHttpClient(ClientName).AddTenantFromBrowserHost(configuration);
                if (inner is not null)
                {
                    builder.ConfigurePrimaryHttpMessageHandler(() => inner);
                }
            })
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
