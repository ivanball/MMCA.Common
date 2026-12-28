using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MMCA.Common.UI.Web.Tests.SameOriginProxy;

namespace MMCA.Common.UI.Web.Tests.ApiPassThrough;

/// <summary>One request the API behind the website received: every header and the raw body bytes.</summary>
internal sealed record ReceivedRequest(
    string Method,
    string Path,
    string Query,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body)
{
    /// <summary>The header as the API read it, or null when it did not arrive.</summary>
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    /// <summary>The cookies of the request as <c>name=value</c> pairs.</summary>
    public IReadOnlyList<string> Cookies() =>
        [.. (Header("Cookie") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}

/// <summary>
/// The API the website hides: records each request once its whole body arrived, then answers what the
/// test asked for (204 by default).
/// </summary>
internal sealed class RecordingApi : IAsyncDisposable
{
    private readonly IHost _host;

    private RecordingApi() =>
        _host = new HostBuilder()
            .ConfigureWebHost(web => web.UseTestServer().Configure(app => app.Run(RecordAndAnswerAsync)))
            .Build();

    public ConcurrentQueue<ReceivedRequest> Received { get; } = new();

    public Func<HttpContext, Task> Answer { get; set; } = context =>
    {
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    };

    public static async Task<RecordingApi> StartAsync()
    {
        var api = new RecordingApi();
        await api._host.StartAsync();
        return api;
    }

    public HttpMessageHandler CreateHandler() => _host.GetTestServer().CreateHandler();

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task RecordAndAnswerAsync(HttpContext context)
    {
        await using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, context.RequestAborted);

        Received.Enqueue(new ReceivedRequest(
            context.Request.Method,
            context.Request.Path.Value ?? string.Empty,
            context.Request.QueryString.Value ?? string.Empty,
            context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
            body.ToArray()));

        await Answer(context);
    }
}

/// <summary>An upstream that fails every attempt the same way, and counts them.</summary>
internal sealed class FailingUpstream(Func<Exception> failure) : HttpMessageHandler
{
    private int _attempts;

    public int Attempts => Volatile.Read(ref _attempts);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _attempts);
        return Task.FromException<HttpResponseMessage>(failure());
    }
}

/// <summary>
/// The website at <see cref="Origin"/> in front of a <see cref="RecordingApi"/>, visited from
/// <see cref="VisitorAddress"/>. The session exchange goes to its own <see cref="FakeGateway"/>, so a
/// refresh nobody asked for shows there.
/// </summary>
internal sealed class PassThroughSite : IAsyncDisposable
{
    public const string Origin = "https://shop.example.com";
    public const string VisitorAddress = "203.0.113.7";
    public const string ForwardKey = "SameOriginApiProxy:ForwardApiRequests";

    private PassThroughSite(FakeGateway sessions, RecordingApi api, IHost host)
    {
        Sessions = sessions;
        Api = api;
        Host = host;
    }

    public FakeGateway Sessions { get; }

    public RecordingApi Api { get; }

    public IHost Host { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<PassThroughSite> StartAsync(
        Action<IEndpointRouteBuilder>? map = null,
        IDictionary<string, string?>? configuration = null,
        HttpMessageHandler? upstream = null,
        string? visitorAddress = VisitorAddress,
        Action<IServiceCollection>? services = null,
        Action<IApplicationBuilder>? beforeRouting = null,
        Action<IApplicationBuilder>? afterRouting = null,
        bool optIn = true,
        bool kestrel = false)
    {
        var sessions = await FakeGateway.StartAsync();
        var api = await RecordingApi.StartAsync();
        try
        {
            var host = await ProxyHost.StartAsync(
                sessions,
                optIn,
                configuration,
                beforeOptIn: services,
                beforeRouting: app =>
                {
                    app.Use((context, next) =>
                    {
                        context.Connection.RemoteIpAddress = visitorAddress is null ? null : IPAddress.Parse(visitorAddress);
                        return next(context);
                    });
                    beforeRouting?.Invoke(app);
                },
                upstream: upstream ?? api.CreateHandler(),
                afterRouting: afterRouting,
                mapEndpoints: map,
                kestrel: kestrel);
            return new PassThroughSite(sessions, api, host);
        }
        catch
        {
            await api.DisposeAsync();
            await sessions.DisposeAsync();
            throw;
        }
    }

    /// <summary>The configuration that sets <c>ForwardApiRequests</c>.</summary>
    public static Dictionary<string, string?> Forwarding(bool forward) =>
        new(StringComparer.OrdinalIgnoreCase) { [ForwardKey] = forward ? "true" : "false" };

    /// <summary>A request to <paramref name="path"/> on the website, with nothing a browser adds.</summary>
    public static HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content = null) =>
        new(method, new Uri(Origin + path)) { Content = content };

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        using var client = Host.GetTestClient();
        return await client.SendAsync(request, Ct);
    }

    /// <summary>The loopback address of a site started on Kestrel.</summary>
    public Uri KestrelAddress() =>
        new(Host.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First());

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync(Ct);
        Host.Dispose();
        await Api.DisposeAsync();
        await Sessions.DisposeAsync();
    }
}
