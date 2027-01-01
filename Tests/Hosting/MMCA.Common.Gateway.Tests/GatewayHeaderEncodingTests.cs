using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Configuration;

namespace MMCA.Common.Gateway.Tests;

/// <summary>
/// Run 17 X-42: a correlation header carrying a non-ASCII byte reaches the gateway's pipeline instead
/// of being refused by Kestrel with an empty 400, so the correlation middleware can replace it. Every
/// other header keeps Kestrel's rule: valid UTF-8 passes (and is forwarded as it came), anything else is a 400. Real Kestrel and raw bytes, because an HTTP client refuses
/// to send such a header and the in-memory test server never parses one.
/// </summary>
public sealed class GatewayHeaderEncodingTests
{
    // "caf\xE9": one byte outside ASCII, as a client in a Latin-1 locale sends it.
    private static readonly byte[] NonAsciiValue = [(byte)'c', (byte)'a', (byte)'f', 0xE9];

    // The same word in UTF-8, which Kestrel accepts in any header.
    private static readonly byte[] Utf8Value = [(byte)'c', (byte)'a', (byte)'f', 0xC3, 0xA9];

    [Fact]
    public async Task ANonAsciiCorrelationHeader_ReachesThePipeline()
    {
        await using var app = await StartGatewayAsync();

        var response = await SendRawAsync(app, "X-Correlation-ID");

        response.Should().StartWith("HTTP/1.1 200").And.Contain("seen:café");
    }

    [Fact]
    public async Task AByteThatIsNotUtf8InAnyOtherHeader_IsStillRefusedByKestrel()
    {
        await using var app = await StartGatewayAsync();

        var response = await SendRawAsync(app, "X-Other");

        response.Should().StartWith("HTTP/1.1 400");
    }

    // Run 26 X-42: the gateway's own client refused to send what Kestrel had accepted, so the caller got a 502.
    [Fact]
    public async Task AUtf8ValueInAnyOtherHeader_ReachesTheServiceBehindTheGateway()
    {
        await using var service = await StartAsync(_ => { }, app => app.MapGet("/ping", EchoOther));
        await using var gateway = await StartAsync(
            builder => builder.Services.AddReverseProxy()
                .LoadFromMemory(
                    [new RouteConfig { RouteId = "all", ClusterId = "service", Match = new RouteMatch { Path = "{**path}" } }],
                    [
                        new ClusterConfig
                        {
                            ClusterId = "service",
                            Destinations = new Dictionary<string, DestinationConfig>(StringComparer.Ordinal)
                            {
                                ["one"] = new() { Address = AddressOf(service).ToString() },
                            },
                        },
                    ])
                .AddMmcaGateway(new GatewaySettings()),
            app => app.MapReverseProxy());

        var response = await SendRawAsync(gateway, "X-Other", Utf8Value);

        response.Should().StartWith("HTTP/1.1 200").And.Contain("seen:café");
    }

    [Fact]
    public void Apply_KeepsTheHostsOwnSelectorForEveryOtherHeader()
    {
        var options = new Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions
        {
            RequestHeaderEncodingSelector = name => name == "X-Host" ? Encoding.UTF8 : null,
        };

        GatewayHeaderEncoding.Apply(options);

        options.RequestHeaderEncodingSelector!("x-correlation-id").Should().Be(Encoding.Latin1);
        options.RequestHeaderEncodingSelector!("X-Host").Should().Be(Encoding.UTF8);
        options.RequestHeaderEncodingSelector!("Accept").Should().BeNull();
    }

    private static string EchoOther(HttpContext context) => "seen:" + context.Request.Headers["X-Other"];

    private static Task<WebApplication> StartGatewayAsync() =>
        StartAsync(
            builder => builder.Services.AddReverseProxy().AddMmcaGateway(new GatewaySettings()),
            app => app.MapGet("/ping", (HttpContext context) => "seen:" + context.Request.Headers["X-Correlation-ID"]));

    private static async Task<WebApplication> StartAsync(Action<WebApplicationBuilder> configure, Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        configure(builder);

        var app = builder.Build();
        map(app);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static Uri AddressOf(WebApplication app) =>
        new(app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First());

    private static async Task<string> SendRawAsync(WebApplication app, string headerName, byte[]? value = null)
    {
        var address = AddressOf(app);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, address.Port, TestContext.Current.CancellationToken);
        await using var stream = tcp.GetStream();

        var request = new List<byte>();
        request.AddRange(Encoding.ASCII.GetBytes($"GET /ping HTTP/1.1\r\nHost: localhost\r\n{headerName}: "));
        request.AddRange(value ?? NonAsciiValue);
        request.AddRange(Encoding.ASCII.GetBytes("\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(request.ToArray(), TestContext.Current.CancellationToken);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }
}
