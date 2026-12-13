using System.Collections;
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Aspire.Tests.Gateway;
using OpenTelemetry.Trace;

namespace MMCA.Common.Aspire.Tests.Telemetry;

/// <summary>
/// The tracing that <c>ConfigureOpenTelemetry()</c> configures never exports the value of an
/// <c>access_token</c> query parameter: a request to <c>/hubs/x?access_token=...&amp;id=1</c> produces
/// spans whose tags do not contain the token, while the endpoint itself still reads the token from the
/// query string. Asserted on what reaches an in-memory exporter attached after the service defaults,
/// both with the instrumentation's own query redaction left on and with it turned off (so only the
/// framework's guarantee stands between the token and the exporter).
/// </summary>
[Collection(InProcessHttpPipelineCollection.Name)]
public sealed class AccessTokenQueryRedactionTests
{
    private const string DisableAspNetCoreQueryRedactionKey = "OTEL_DOTNET_EXPERIMENTAL_ASPNETCORE_DISABLE_URL_QUERY_REDACTION";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HubRequestWithAccessTokenInTheQuery_ExportsNoTagContainingTheToken(bool disableInstrumentationRedaction)
    {
        string token = "abc" + Guid.NewGuid().ToString("N");
        var exported = new LockedActivityList();
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = string.Empty,
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = string.Empty,
        };
        if (disableInstrumentationRedaction)
        {
            settings[DisableAspNetCoreQueryRedactionKey] = "true";
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.ConfigureOpenTelemetry();
        builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddInMemoryExporter(exported));

        await using WebApplication app = builder.Build();
        app.MapGet("/hubs/x", (HttpRequest request) => Results.Text(request.Query["access_token"].ToString()));
        await app.StartAsync(TestContext.Current.CancellationToken);
        var provider = app.Services.GetRequiredService<TracerProvider>();

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage response = await client.GetAsync(
            new Uri($"/hubs/x?access_token={token}&id=1", UriKind.Relative),
            TestContext.Current.CancellationToken);

        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .Should().Be(token, "the hub still authenticates from the query-string bearer");

        Activity serverSpan = await WaitForServerSpanAsync(exported, provider, "/hubs/x");

        string? query = serverSpan.GetTagItem("url.query") as string ?? serverSpan.GetTagItem("http.target") as string;
        query.Should().NotBeNull("the instrumentation records the query of the request");
        query.Should().Contain("access_token=");
        if (disableInstrumentationRedaction)
        {
            query.Should().Contain("access_token=REDACTED").And.Contain("id=1", "only the access_token value is replaced");
        }

        AllTagValues(exported.Snapshot()).Should().NotContain(
            value => value.Contains(token, StringComparison.Ordinal),
            "no exported tag may carry the access_token value");
    }

    [Fact]
    public void ClientSpanWithAccessTokenInTheUrlTags_IsExportedWithTheValueReplaced()
    {
        string token = "abc" + Guid.NewGuid().ToString("N");
        string sourceName = "Test.AccessTokenRedaction." + Guid.NewGuid().ToString("N");
        var exported = new LockedActivityList();

        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = string.Empty,
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = string.Empty,
        });
        builder.ConfigureOpenTelemetry();
        builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing
            .AddSource(sourceName)
            .AddInMemoryExporter(exported));

        using IHost host = builder.Build();
        var provider = host.Services.GetRequiredService<TracerProvider>();

        using (var source = new ActivitySource(sourceName))
        {
            using Activity? call = source.StartActivity(
                "GET",
                ActivityKind.Client,
                default(ActivityContext),
                [
                    new KeyValuePair<string, object?>("url.full", $"https://api.example.com/hubs/x?access_token={token}&id=1"),
                    new KeyValuePair<string, object?>("url.query", $"access_token={token}&id=1"),
                    new KeyValuePair<string, object?>("http.target", $"/hubs/x?id=1&ACCESS_TOKEN={token}"),
                    new KeyValuePair<string, object?>("http.url", $"https://api.example.com/hubs/x?access_token={token}#frag"),
                ]);
            call.Should().NotBeNull();
        }

        provider.ForceFlush();

        Activity span = exported.Snapshot().Should().ContainSingle(activity => activity.Source.Name == sourceName).Subject;
        AllTagValues([span]).Should().NotContain(value => value.Contains(token, StringComparison.Ordinal));
        span.GetTagItem("url.full").Should().Be("https://api.example.com/hubs/x?access_token=REDACTED&id=1");
        span.GetTagItem("url.query").Should().Be("access_token=REDACTED&id=1");
        span.GetTagItem("http.target").Should().Be("/hubs/x?id=1&ACCESS_TOKEN=REDACTED");
        span.GetTagItem("http.url").Should().Be("https://api.example.com/hubs/x?access_token=REDACTED#frag");
    }

    private static IEnumerable<string> AllTagValues(IEnumerable<Activity> activities) =>
        activities.SelectMany(activity => activity.TagObjects)
            .Select(tag => tag.Value?.ToString() ?? string.Empty)
            .Concat(activities.Select(activity => activity.DisplayName));

    /// <summary>
    /// The server span ends after the response reaches the in-memory client, so wait (bounded) for
    /// it to be exported.
    /// </summary>
    private static async Task<Activity> WaitForServerSpanAsync(LockedActivityList exported, TracerProvider provider, string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            provider.ForceFlush();
            Activity? span = exported.Snapshot().FirstOrDefault(activity =>
                activity.Kind == ActivityKind.Server
                && string.Equals(activity.GetTagItem("url.path") as string, path, StringComparison.Ordinal));
            if (span is not null)
            {
                return span;
            }

            DateTime.UtcNow.Should().BeBefore(deadline, "the request's server span must be exported");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A thread-safe collection the in-memory exporter appends to from the request thread.</summary>
    private sealed class LockedActivityList : ICollection<Activity>
    {
        private readonly List<Activity> _items = [];
        private readonly Lock _gate = new();

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _items.Count;
                }
            }
        }

        public bool IsReadOnly => false;

        public Activity[] Snapshot()
        {
            lock (_gate)
            {
                return [.. _items];
            }
        }

        public void Add(Activity item)
        {
            lock (_gate)
            {
                _items.Add(item);
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _items.Clear();
            }
        }

        public bool Contains(Activity item)
        {
            lock (_gate)
            {
                return _items.Contains(item);
            }
        }

        public void CopyTo(Activity[] array, int arrayIndex)
        {
            lock (_gate)
            {
                _items.CopyTo(array, arrayIndex);
            }
        }

        public bool Remove(Activity item)
        {
            lock (_gate)
            {
                return _items.Remove(item);
            }
        }

        public IEnumerator<Activity> GetEnumerator() => ((IEnumerable<Activity>)Snapshot()).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
