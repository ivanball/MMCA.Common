using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Webhooks;

namespace MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands;

/// <summary>
/// A host gives a command that is queued in bulk a lane of its own, so the burst does not hold up the
/// commands scheduled after it (ADC local test run 26: a password reset waited behind every ticket
/// invitation).
/// </summary>
[Collection(nameof(InternalCommandProcessorTests))]
public sealed class AddInternalCommandLaneTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task TheSharedLoop_SkipsTheRowsOfEveryLane()
    {
        await _connection.OpenAsync(Ct);
        await using var context = InternalCommandTestHarness.InternalCommandTestContext.Create(_connection);
        var due = InternalCommandTestHarness.EpochUtc;
        var bulkOne = InternalCommandTestHarness.Seed(context, new LaneProbeCommand("receiver", "bulk"), due.AddSeconds(-60));
        var bulkTwo = InternalCommandTestHarness.Seed(context, new SecondBulkCommand(), due.AddSeconds(-50));
        InternalCommandTestHarness.Seed(context, new RecordingCommand("reset"), due);
        context.ChangeTracker.Clear();
        var log = new ExecutionLog();
        var (processor, services) = InternalCommandTestHarness.CreateProcessor(
            context,
            InternalCommandTestHarness.Settings(batchSize: 1),
            new FakeTimeProvider(InternalCommandTestHarness.Epoch),
            collection =>
            {
                InternalCommandTestHarness.AddRecordingCommandPipeline(collection, log);
                collection.AddInternalCommandLane<LaneProbeCommand>(Configuration(), "one");
                collection.AddInternalCommandLane<SecondBulkCommand>(Configuration(), "two");
            });

        await using (services.ConfigureAwait(true))
        using (processor)
        {
            await processor.ProcessDueCommandsAsync(Ct);
        }

        log.Executions.Select(e => e.Value).Should().Equal(
            ["reset"], "a batch of one would hold only the oldest bulk row if the lanes' rows were not skipped");
        context.ChangeTracker.Clear();
        var untouched = await context.Set<InternalCommandMessage>().AsNoTracking()
            .Where(c => c.Id == bulkOne.Id || c.Id == bulkTwo.Id).ToListAsync(Ct);
        untouched.Should().HaveCount(2).And.AllSatisfy(row => row.ClaimedBy.Should().BeNull());
    }

    [Fact]
    public void TwoCommandsAndTheWebhooks_EachGetALane()
    {
        var services = new ServiceCollection();
        var configuration = Configuration(("Webhooks:Enabled", "true"));

        // The webhook lane registered last: it must not give way to a lane another command has.
        services.AddInternalCommandLane<LaneProbeCommand>(configuration, "one");
        services.AddInternalCommandLane<SecondBulkCommand>(configuration, "two");
        services.AddWebhooks(configuration);

        Lanes(services).Should().BeEquivalentTo(
        [
            new InternalCommandLaneOwnership("one", InternalCommandNameResolver.GetStorageName(typeof(LaneProbeCommand))),
            new InternalCommandLaneOwnership("two", InternalCommandNameResolver.GetStorageName(typeof(SecondBulkCommand))),
            new InternalCommandLaneOwnership(WebhookDeliveryLane.LaneName, WebhookDeliveryLane.CommandType),
        ]);
        services.Count(IsLaneService).Should().Be(3);
    }

    [Fact]
    public void TheSameCommandTwice_GetsOneLane()
    {
        var services = new ServiceCollection();

        services.AddInternalCommandLane<LaneProbeCommand>(Configuration(), "one");
        services.AddInternalCommandLane<LaneProbeCommand>(Configuration(), "one");

        Lanes(services).Should().ContainSingle();
        services.Count(IsLaneService).Should().Be(1);
    }

    [Fact]
    public void ALaneNameAnotherCommandHas_IsRefused()
    {
        var services = new ServiceCollection();
        services.AddInternalCommandLane<LaneProbeCommand>(Configuration(), "one");

        var add = () => services.AddInternalCommandLane<SecondBulkCommand>(Configuration(), "one");

        add.Should().Throw<ArgumentException>().WithMessage("*'one'*");
    }

    [Fact]
    public void AHostThatDrainsNoQueue_GetsNoLane()
    {
        var services = new ServiceCollection();

        services.AddInternalCommandLane<LaneProbeCommand>(Configuration(("InternalCommands:Enabled", "false")), "one");

        services.Should().BeEmpty();
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Key, (string?)v.Value)))
            .Build();

    private static IEnumerable<InternalCommandLaneOwnership> Lanes(IServiceCollection services) =>
        services.Where(d => !d.IsKeyedService).Select(d => d.ImplementationInstance).OfType<InternalCommandLaneOwnership>();

    private static bool IsLaneService(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationFactory is not null;

    /// <summary>A second command type with a lane.</summary>
    private sealed record SecondBulkCommand : IInternalCommand;
}
