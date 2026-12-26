using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Transports;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Abstractions;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Outbox.Administration;

/// <summary>
/// <see cref="OutboxAdministration"/> on a host that owns two databases, the second of which cannot be
/// reached: the operator gets a failure that names the database, and rows already reset in the first
/// one still wake the processor.
/// </summary>
public sealed class OutboxAdministrationUnreachableSourceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2025, 5, 9, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The source visited second: the configured outbox home.</summary>
    private static readonly string UnreachableName = OwnerRouting.ConfiguredKey.ToString();

    private readonly OwnerRoutingRelationalContext _healthy = OwnerRoutingRelationalContext.Create();
    private readonly List<ApplicationDbContext> _contexts = [];
    private readonly List<ServiceProvider> _providers = [];
    private readonly Mock<IOutboxSignal> _signal = new();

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
    public async Task ReplayDeadLetters_WithAnUnreachableSource_FailsUnavailableAndSignalsTheRowsAlreadyReset(bool retries)
    {
        var row = await SeedAsync(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = "Test.Event, Test",
            Payload = "{}",
            OccurredOn = Now.UtcDateTime.AddHours(-2),
            RetryCount = 3,
            DeadLetteredOn = Now.UtcDateTime.AddHours(-1),
            DeadLetterReason = "retries_exhausted",
        });

        var result = await CreateSut(Unreachable(retries)).ReplayDeadLettersAsync(null, null, TestContext.Current.CancellationToken);

        ShouldBeUnavailable(result);
        (await ReloadAsync(row.Id)).DeadLetteredOn.Should().BeNull("the first database was reachable, so its row is back in the queue");
        _signal.Verify(s => s.Signal(), Times.Once, "a row already reset must not wait out the polling interval");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepublishProcessed_WithAnUnreachableSource_FailsUnavailableAndSignalsTheRowsAlreadyReset(bool retries)
    {
        var row = await SeedAsync(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = typeof(UnreachableSourceIntegrationEvent).AssemblyQualifiedName!,
            Payload = "{}",
            OccurredOn = Now.UtcDateTime.AddHours(-2),
            ProcessedOn = Now.UtcDateTime.AddHours(-1),
        });

        var result = await CreateSut(Unreachable(retries)).RepublishProcessedAsync(
            Now.UtcDateTime.AddHours(-3), Now.UtcDateTime, TestContext.Current.CancellationToken);

        ShouldBeUnavailable(result);
        (await ReloadAsync(row.Id)).ProcessedOn.Should().BeNull("the first database was reachable, so its row is back in the queue");
        _signal.Verify(s => s.Signal(), Times.Once, "a row already reset must not wait out the polling interval");
    }

    [Fact]
    public async Task ReplayDeadLetters_WithAnUnreachableSourceAndNothingReset_DoesNotSignal()
    {
        var result = await CreateSut(Unreachable(retries: false)).ReplayDeadLettersAsync(null, null, TestContext.Current.CancellationToken);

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
        await sut.Invoking(s => s.ReplayDeadLettersAsync(null, null, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
        await sut.Invoking(s => s.RepublishProcessedAsync(Now.UtcDateTime.AddHours(-3), Now.UtcDateTime, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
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

    private OutboxAdministration CreateSut(ApplicationDbContext second)
    {
        var provider = new ServiceCollection()
            .AddSingleton<IDbContextFactory>(OwnerRouting.Factory(second, _healthy, second).Object)
            .BuildServiceProvider();
        _providers.Add(provider);

        return new OutboxAdministration(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OutboxAdministration>.Instance,
            Options.Create(new OutboxSettings { MaxRetries = 3, DataSource = DataSource.Sqlite }),
            new FrameworkTableTargets(OwnerRouting.Registry(), new DefaultDataSourceResolver()),
            _signal.Object,
            new InboxPosture(new MessageBusSettings { Provider = MessageBusProviders.RabbitMq }, new InboxSettings()),
            new FakeTimeProvider(Now));
    }

    private async Task<OutboxMessage> SeedAsync(OutboxMessage row)
    {
        _healthy.Set<OutboxMessage>().Add(row);
        await _healthy.SaveChangesAsync(TestContext.Current.CancellationToken);
        _healthy.ChangeTracker.Clear();
        return row;
    }

    private Task<OutboxMessage> ReloadAsync(Guid id) =>
        _healthy.Set<OutboxMessage>().AsNoTracking().SingleAsync(m => m.Id == id, TestContext.Current.CancellationToken);

    private sealed record UnreachableSourceIntegrationEvent : BaseDomainEvent, IIntegrationEvent;
}
