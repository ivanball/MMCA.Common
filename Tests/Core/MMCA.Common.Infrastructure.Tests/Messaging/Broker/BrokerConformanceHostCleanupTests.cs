using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Tests.Shared.Messaging;

namespace MMCA.Common.Infrastructure.Tests.Messaging.Broker;

/// <summary>
/// The broker conformance base starts a real transport host for every scenario. A host that fails to
/// become ready is never handed to the scenario, so the base itself must stop what it started and
/// dispose the provider: a receiver left running keeps consuming from the broker the other tests share.
/// </summary>
public sealed class BrokerConformanceHostCleanupTests
{
    [Fact]
    public async Task HostedServiceThatFailsToStart_StopsTheOnesAlreadyStarted_AndDisposesTheHost()
    {
        var running = new RecordingReceiver();
        var failing = new RecordingReceiver(new InvalidOperationException("the broker refused the connection"));
        var scenarios = new ProbeScenarios([running, failing]);

        // The scenario that consumes no topic, so it never waits for a binding.
        var act = scenarios.Publish_ToATopicNoQueueConsumes_Succeeds;

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("the broker refused the connection");
        running.Started.Should().BeTrue();
        running.Stopped.Should().BeTrue("a started receiver would keep consuming after its test failed");
        running.Disposed.Should().BeTrue("the provider owns the receiver's connection");
        failing.Disposed.Should().BeTrue("a receiver that failed half way may already hold a connection");
    }

    [Fact]
    public async Task QueueThatNeverBecomesReady_StopsAndDisposesTheHost()
    {
        var running = new RecordingReceiver();
        var scenarios = new ProbeScenarios([running], new TimeoutException("the queue was never bound"));

        var act = scenarios.Publish_ReachesTheSubscribedQueue_WithBodyAndHeadersIntact;

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("the queue was never bound");
        running.Started.Should().BeTrue();
        running.Stopped.Should().BeTrue("a started receiver would keep consuming after its test failed");
        running.Disposed.Should().BeTrue("the provider owns the receiver's connection");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostThatFailsToStart_AndThenToStop_StillReportsTheStartFailure(bool failsWaitingForTheQueue)
    {
        var running = new RecordingReceiver(stopFailure: new InvalidOperationException("the receiver refused to stop"));
        var startFailure = new TimeoutException("the broker never became ready");
        var scenarios = failsWaitingForTheQueue
            ? new ProbeScenarios([running], startFailure)
            : new ProbeScenarios([running, new RecordingReceiver(startFailure)]);

        var act = scenarios.Publish_ReachesTheSubscribedQueue_WithBodyAndHeadersIntact;

        (await act.Should().ThrowAsync<TimeoutException>("the clean-up failure is not why the scenario failed"))
            .Which.Should().BeSameAs(startFailure);
        running.Disposed.Should().BeTrue("a receiver that does not stop must still give its connection back");
        TestContext.Current.TestOutputHelper!.Output.Should().Contain("the receiver refused to stop", "the second failure stays visible");
    }

    /// <summary>
    /// The shared scenarios over receivers that only record what happens to them. Private, so xUnit does
    /// not collect the inherited scenarios.
    /// </summary>
    private sealed class ProbeScenarios(RecordingReceiver[] receivers, Exception? readinessFailure = null)
        : BrokerTransportConformanceTestsBase
    {
        protected override void RegisterTransport(IServiceCollection services, MessageBusSettings settings, IConfiguration configuration, BrokerTopology topology)
        {
            foreach (var receiver in receivers)
            {
                // Through a factory, so the provider owns and disposes the instance.
                services.AddSingleton<IHostedService>(_ => receiver);
            }
        }

        protected override Task<IReadOnlyList<DeadLetteredMessage>> ReadDeadLettersAsync(string queue) =>
            Task.FromResult<IReadOnlyList<DeadLetteredMessage>>([]);

        protected override Task WaitUntilReceivingAsync(string queue, IReadOnlyList<string> topics, int receivers) =>
            readinessFailure is null ? Task.CompletedTask : Task.FromException(readinessFailure);

        protected override Task AssertSettledAsync(string queue) => Task.CompletedTask;
    }

    private sealed class RecordingReceiver(Exception? startFailure = null, Exception? stopFailure = null) : IHostedService, IDisposable
    {
        public bool Started { get; private set; }

        public bool Stopped { get; private set; }

        public bool Disposed { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (startFailure is not null)
            {
                return Task.FromException(startFailure);
            }

            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stopped = true;
            return stopFailure is null ? Task.CompletedTask : Task.FromException(stopFailure);
        }

        public void Dispose() => Disposed = true;
    }
}
