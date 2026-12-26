using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MMCA.Common.Testing.Conformance;
using MMCA.Common.Testing.Fixtures;
using Xunit;

namespace MMCA.Common.Testing.Tests.Conformance;

/// <summary>
/// <see cref="GracefulShutdownTestsBase{TEntryPoint}"/> must fail on the host it exists to catch: one
/// whose service ignores the stop signal. <c>StopAsync</c> returns normally for that host, so the gate
/// used to pass on it.
/// </summary>
public sealed class GracefulShutdownTestsBaseTests
{
    [Fact]
    public async Task AHostWhoseServicesDrain_Passes()
    {
        var act = () => new Gate(stubborn: false).Host_StopsGracefully_FiringLifetimeEventsWithinTimeout();

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task AServiceThatIgnoresTheStopSignal_Fails()
    {
        var act = () => new Gate(stubborn: true).Host_StopsGracefully_FiringLifetimeEventsWithinTimeout();

        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("must drain");
    }

    [Fact]
    public async Task AServiceThatIgnoresTheStopSignal_Fails_WhenTheHostsOwnTimeoutIsTheShorterOne()
    {
        var act = () => new Gate(stubborn: true, hostTimeout: TimeSpan.FromSeconds(1), seconds: 20)
            .Host_StopsGracefully_FiringLifetimeEventsWithinTimeout();

        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("must drain");
    }

    private sealed class EntryPoint;

    private sealed class Gate(bool stubborn, TimeSpan? hostTimeout = null, int seconds = 1) : GracefulShutdownTestsBase<EntryPoint>
    {
        protected override int ShutdownTimeoutSeconds => stubborn ? seconds : 20;

        protected override ProductionHostApplicationFactory<EntryPoint> CreateFactory() => new Factory(stubborn, hostTimeout);
    }

    private sealed class Factory(bool stubborn, TimeSpan? hostTimeout) : ProductionHostApplicationFactory<EntryPoint>
    {
        private readonly ManualResetEventSlim _started = new();

        // The gate's own allowance is a guess that a busy machine can outlast; these tests must not guess.
        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);
            _started.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            return host;
        }

        protected override IHostBuilder CreateHostBuilder() =>
            new HostBuilder().ConfigureWebHost(web => web
                .UseContentRoot(AppContext.BaseDirectory)
                .Configure(app => app.Run(_ => Task.CompletedTask))
                .ConfigureServices(services =>
                {
                    services.AddHostedService(_ => new Worker(stubborn, _started));
                    if (hostTimeout is { } limit)
                    {
                        services.Configure<HostOptions>(options => options.ShutdownTimeout = limit);
                    }
                }));

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _started.Dispose();
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.UseContentRoot(AppContext.BaseDirectory);
    }

    private sealed class Worker(bool stubborn, ManualResetEventSlim started) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            started.Set();
            return Task.Delay(Timeout.Infinite, stubborn ? CancellationToken.None : stoppingToken);
        }
    }
}
