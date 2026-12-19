using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Web.Services;

namespace MMCA.Common.UI.Web.Tests.Services;

/// <summary>
/// Pins <see cref="BrowserHostTenantHandler"/>: the tenant header on a server-side API call is set
/// only by this handler, from the host name of the visitor's request in scope. A header already on the
/// request (default request headers included) is always removed; a mapped host name, matched without
/// regard to case or port, sets the mapped tenant; an unmapped host name or no request in scope sends
/// no tenant header at all (never a default tenant); and the header name follows
/// <see cref="BrowserHostTenantSettings.HeaderName"/>.
/// </summary>
public sealed class BrowserHostTenantHandlerTests
{
    private const string DefaultHeader = "X-Tenant-Id";
    private const string AcmeHost = "acme.example.com";
    private const string GlobexHost = "globex.example.com";
    private static readonly Uri ApiUri = new("https://api.internal.example.com/Tickets");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // -- A mapped host --
    [Fact]
    public async Task KnownHost_SetsTheMappedTenant()
    {
        var (client, inner) = CreateClient(Visitor(AcmeHost));

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.GetValues(DefaultHeader).Should().ContainSingle().Which.Should().Be("acme");
    }

    [Fact]
    public async Task KnownHost_EachHostGetsItsOwnTenant()
    {
        var (client, inner) = CreateClient(Visitor(GlobexHost));

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.GetValues(DefaultHeader).Should().ContainSingle().Which.Should().Be("globex");
    }

    [Theory]
    [InlineData("ACME.EXAMPLE.COM")]
    [InlineData("Acme.Example.Com")]
    public async Task HostMatch_IgnoresCase(string host)
    {
        var (client, inner) = CreateClient(Visitor(host));

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.GetValues(DefaultHeader).Should().ContainSingle().Which.Should().Be("acme");
    }

    [Theory]
    [InlineData(443)]
    [InlineData(8443)]
    [InlineData(5001)]
    public async Task HostMatch_IgnoresThePort(int port)
    {
        var (client, inner) = CreateClient(Visitor(AcmeHost, port));

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.GetValues(DefaultHeader).Should().ContainSingle().Which.Should().Be("acme");
    }

    [Fact]
    public async Task HostMatch_IgnoresCaseAndPortTogether()
    {
        var (client, inner) = CreateClient(Visitor("GLOBEX.example.COM", 8080));

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.GetValues(DefaultHeader).Should().ContainSingle().Which.Should().Be("globex");
    }

    [Fact]
    public async Task KnownHost_ReplacesATenantAlreadyOnTheRequest()
    {
        var (client, inner) = CreateClient(Visitor(AcmeHost));
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUri);
        request.Headers.TryAddWithoutValidation(DefaultHeader, "globex");

        await client.SendAsync(request, Ct);

        inner.LastRequest!.Headers.GetValues(DefaultHeader).Should().ContainSingle().Which.Should().Be("acme");
    }

    // -- No tenant: an unmapped host, or no request in scope --
    [Fact]
    public async Task UnknownHost_SendsNoTenantHeader()
    {
        var (client, inner) = CreateClient(Visitor("initech.example.com"));

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.Contains(DefaultHeader).Should().BeFalse("an unmapped host never falls back to a default tenant");
    }

    [Fact]
    public async Task UnknownHost_RemovesATenantAlreadyOnTheRequest()
    {
        var (client, inner) = CreateClient(Visitor("initech.example.com"));
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUri);
        request.Headers.TryAddWithoutValidation(DefaultHeader, "acme");

        await client.SendAsync(request, Ct);

        inner.LastRequest!.Headers.Contains(DefaultHeader).Should().BeFalse();
    }

    [Fact]
    public async Task SubdomainOfAKnownHost_IsNotAMatch()
    {
        var (client, inner) = CreateClient(Visitor("evil." + AcmeHost));

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.Contains(DefaultHeader).Should().BeFalse();
    }

    [Fact]
    public async Task NoRequestInScope_SendsNoTenantHeader()
    {
        var (client, inner) = CreateClient(httpContext: null);

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.Contains(DefaultHeader).Should().BeFalse("a background call has no visitor and gets no default tenant");
    }

    [Fact]
    public async Task NoRequestInScope_RemovesATenantAlreadyOnTheRequest()
    {
        var (client, inner) = CreateClient(httpContext: null);
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUri);
        request.Headers.TryAddWithoutValidation(DefaultHeader, "acme");

        await client.SendAsync(request, Ct);

        inner.LastRequest!.Headers.Contains(DefaultHeader).Should().BeFalse();
    }

    [Fact]
    public async Task RequestWithNoHost_SendsNoTenantHeader()
    {
        var (client, inner) = CreateClient(new DefaultHttpContext());

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.Contains(DefaultHeader).Should().BeFalse();
    }

    // -- Default request headers can never name the tenant --
    [Fact]
    public async Task DefaultRequestHeaderTenant_NeverReachesTheWire_WhenTheHostIsUnknown()
    {
        var (client, inner) = CreateClient(Visitor("initech.example.com"));
        client.DefaultRequestHeaders.TryAddWithoutValidation(DefaultHeader, "globex");

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.Contains(DefaultHeader).Should().BeFalse();
    }

    [Fact]
    public async Task DefaultRequestHeaderTenant_NeverReachesTheWire_WithNoRequestInScope()
    {
        var (client, inner) = CreateClient(httpContext: null);
        client.DefaultRequestHeaders.TryAddWithoutValidation(DefaultHeader, "globex");

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.Contains(DefaultHeader).Should().BeFalse();
    }

    [Fact]
    public async Task DefaultRequestHeaderTenant_IsReplacedByTheMappedTenant_WhenTheHostIsKnown()
    {
        var (client, inner) = CreateClient(Visitor(AcmeHost));
        client.DefaultRequestHeaders.TryAddWithoutValidation(DefaultHeader, "globex");

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.GetValues(DefaultHeader).Should().ContainSingle().Which.Should().Be("acme");
    }

    // -- HeaderName --
    [Fact]
    public async Task CustomHeaderName_CarriesTheTenant_AndTheDefaultNameIsNotUsed()
    {
        var (client, inner) = CreateClient(Visitor(AcmeHost), headerName: "X-Organization");

        await client.GetAsync(ApiUri, Ct);

        inner.LastRequest!.Headers.GetValues("X-Organization").Should().ContainSingle().Which.Should().Be("acme");
        inner.LastRequest.Headers.Contains(DefaultHeader).Should().BeFalse();
    }

    [Fact]
    public async Task CustomHeaderName_AHeaderOfThatNameAlreadyOnTheRequest_IsRemoved_WhenTheHostIsUnknown()
    {
        var (client, inner) = CreateClient(Visitor("initech.example.com"), headerName: "X-Organization");
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUri);
        request.Headers.TryAddWithoutValidation("X-Organization", "acme");

        await client.SendAsync(request, Ct);

        inner.LastRequest!.Headers.Contains("X-Organization").Should().BeFalse();
    }

    [Fact]
    public async Task CustomHeaderName_AHeaderOfThatNameAlreadyOnTheRequest_IsReplaced_WhenTheHostIsKnown()
    {
        var (client, inner) = CreateClient(Visitor(GlobexHost), headerName: "X-Organization");
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUri);
        request.Headers.TryAddWithoutValidation("X-Organization", "acme");

        await client.SendAsync(request, Ct);

        inner.LastRequest!.Headers.GetValues("X-Organization").Should().ContainSingle().Which.Should().Be("globex");
    }

    // -- Helpers --
    private static DefaultHttpContext Visitor(string host, int? port = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = port is null ? new HostString(host) : new HostString(host, port.Value);
        return context;
    }

    private static (HttpClient Client, CapturingHandler Inner) CreateClient(HttpContext? httpContext, string? headerName = null)
    {
        var settings = new BrowserHostTenantSettings();
        if (headerName is not null)
        {
            settings.HeaderName = headerName;
        }

        settings.Hosts[AcmeHost] = "acme";
        settings.Hosts[GlobexHost] = "globex";

        var inner = new CapturingHandler();
        var handler = new BrowserHostTenantHandler(new HttpContextAccessor { HttpContext = httpContext }, Options.Create(settings))
        {
            InnerHandler = inner,
        };

        return (new HttpClient(handler), inner);
    }

    /// <summary>Stub inner handler that records the request the pipeline produced.</summary>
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
