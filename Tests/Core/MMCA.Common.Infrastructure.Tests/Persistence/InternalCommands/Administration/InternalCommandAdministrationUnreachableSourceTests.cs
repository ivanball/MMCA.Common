using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Administration;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Abstractions;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands.Administration;

/// <summary>
/// <see cref="InternalCommandAdministration"/> on a host that owns two databases, the second of which
/// cannot be reached: the operator gets a failure that names the database, and rows already requeued
/// in the first one still wake the processor.
/// </summary>
public sealed class InternalCommandAdministrationUnreachableSourceTests : IDisposable
{
    /// <summary>The source visited second: the configured scheduling home.</summary>
    private static readonly string UnreachableName = OwnerRouting.ConfiguredKey.ToString();

    private readonly OwnerRoutingRelationalContext _healthy = OwnerRoutingRelationalContext.Create();
    private readonly List<ApplicationDbContext> _contexts = [];
    private readonly List<ServiceProvider> _providers = [];
    private readonly Mock<IInternalCommandSignal> _signal = new();

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();

        foreach (var context in _contexts)
            context.Dispose();

        _healthy.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountPending_WithAnUnreachableSource_FailsUnavailableNamingIt(bool retries)
    {
        var result = await CreateSut(Unreachable(retries)).CountPendingAsync(null, TestContext.Current.CancellationToken);

        ShouldBeUnavailable(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListDeadLetters_WithAnUnreachableSource_FailsUnavailableNamingIt(bool retries)
    {
        var result = await CreateSut(Unreachable(retries)).ListDeadLettersAsync(null, 0, 10, TestContext.Current.CancellationToken);

        ShouldBeUnavailable(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requeue_WithAnUnreachableSource_FailsUnavailableAndSignalsTheRowsAlreadyReset(bool retries)
    {
        var row = await SeedDeadLetterAsync();

        var result = await CreateSut(Unreachable(retries)).RequeueAsync(null, null, TestContext.Current.CancellationToken);

        ShouldBeUnavailable(result);
        (await OwnerRouting.CommandRowsAsync(_healthy)).Single(c => c.Id == row.Id).DeadLetteredOn
            .Should().BeNull("the first database was reachable, so its row is back in the queue");
        _signal.Verify(s => s.Signal(), Times.Once, "a row already requeued must not wait out the polling interval");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurgeProcessed_WithAnUnreachableSource_FailsUnavailableNamingIt(bool retries)
    {
        var result = await CreateSut(Unreachable(retries))
            .PurgeProcessedAsync(null, TimeSpan.FromDays(7), TestContext.Current.CancellationToken);

        ShouldBeUnavailable(result);
    }

    [Fact]
    public async Task Requeue_WithAnUnreachableSourceAndNothingReset_DoesNotSignal()
    {
        var result = await CreateSut(Unreachable(retries: false)).RequeueAsync(null, null, TestContext.Current.CancellationToken);

        ShouldBeUnavailable(result);
        _signal.Verify(s => s.Signal(), Times.Never);
    }

    [Fact]
    public async Task CountPending_NarrowedToTheReachableSource_Succeeds()
    {
        var result = await CreateSut(Unreachable(retries: false))
            .CountPendingAsync(OwnerRouting.OwnerKey.ToString(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue("the operator can still work on the databases that answer");
    }

    [Fact]
    public async Task EveryOperation_Cancelled_PropagatesTheCancellation()
    {
        var sut = CreateSut(Unreachable(retries: false));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await sut.Invoking(s => s.CountPendingAsync(null, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
        await sut.Invoking(s => s.ListDeadLettersAsync(null, 0, 10, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
        await sut.Invoking(s => s.RequeueAsync(null, null, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
        await sut.Invoking(s => s.PurgeProcessedAsync(null, TimeSpan.FromDays(7), cts.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    private static void ShouldBeUnavailable(Result result)
    {
        var error = result.Errors.Should().ContainSingle().Which;
        error.Type.Should().Be(ErrorType.Unavailable);
        error.Message.Should().Contain(UnreachableName, "the operator needs to know which database did not answer");
    }

    private OwnerRoutingRelationalContext Unreachable(bool retries)
    {
        var context = OwnerRoutingRelationalContext.CreateUnreachable(retries);
        _contexts.Add(context);
        return context;
    }

    private InternalCommandAdministration CreateSut(ApplicationDbContext second)
    {
        var provider = new ServiceCollection()
            .AddSingleton<IDbContextFactory>(OwnerRouting.Factory(second, _healthy, second).Object)
            .BuildServiceProvider();
        _providers.Add(provider);

        return new InternalCommandAdministration(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<InternalCommandAdministration>.Instance,
            Options.Create(InternalCommandTestHarness.Settings()),
            new FrameworkTableTargets(OwnerRouting.Registry(), new DefaultDataSourceResolver()),
            _signal.Object,
            new FakeTimeProvider(InternalCommandTestHarness.Epoch));
    }

    private async Task<InternalCommandMessage> SeedDeadLetterAsync()
    {
        var row = InternalCommandTestHarness.Seed(_healthy, new RecordingCommand("abandoned"), InternalCommandTestHarness.EpochUtc, attempts: 3);
        row.DeadLetteredOn = InternalCommandTestHarness.EpochUtc;
        await _healthy.SaveChangesAsync(TestContext.Current.CancellationToken);
        _healthy.ChangeTracker.Clear();
        return row;
    }
}
