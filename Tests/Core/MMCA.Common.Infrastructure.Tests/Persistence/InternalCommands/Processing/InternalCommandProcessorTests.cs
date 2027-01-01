using System.Globalization;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.Webhooks.Delivery;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Persistence.Polling;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands.Processing;

/// <summary>
/// Tests for <see cref="InternalCommandProcessor"/>: which rows a cycle picks up, that execution
/// goes through the decorated handler registration, the claim lease, the retry and dead-letter
/// policy, and the principal restored around a deferred execution.
/// <para>
/// Runs in a non-parallel collection: <c>internal_commands.pending.depth</c> reads a process-wide
/// static that every processor cycle writes, so a cycle in another test class running in parallel
/// could overwrite it between this class's cycle and its gauge read.
/// </para>
/// </summary>
[Collection(nameof(InternalCommandProcessorTests))]
public sealed class InternalCommandProcessorTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly InternalCommandTestHarness.InternalCommandTestContext _context;
    private readonly FakeTimeProvider _clock = new(InternalCommandTestHarness.Epoch);
    private readonly ExecutionLog _log = new();

    /// <summary>
    /// Every provider a test built, disposed together at the end. Held here rather than with a
    /// <see langword="using"/> per test because the provider is <see cref="IAsyncDisposable"/> and a
    /// <see langword="using"/> declaration over one is an analyzer error in this repo.
    /// </summary>
    private readonly List<ServiceProvider> _providers = [];

    public InternalCommandProcessorTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = InternalCommandTestHarness.InternalCommandTestContext.Create(_connection);
    }

    public void Dispose()
    {
        foreach (var provider in _providers)
        {
            provider.Dispose();
        }

        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Cycle_ADueCommand_RunsThroughTheDecoratedHandlerAndCompletesTheRow()
    {
        var row = Seed(new RecordingCommand("payload"), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().ContainSingle().Which.Value.Should().Be("payload");
        var stored = await ReloadAsync(row.Id);
        stored.ProcessedOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        stored.Attempts.Should().Be(1);
        stored.ClaimedBy.Should().BeNull("a completed row releases its lease");
        stored.DeadLetteredOn.Should().BeNull();
    }

    [Fact]
    public async Task Cycle_ACommandTheValidatingDecoratorRejects_NeverReachesTheHandlerAndRetries()
    {
        // An empty Value fails RecordingCommandValidator, so a run that never reaches the handler is
        // proof the processor resolved the DECORATED registration rather than the bare handler.
        var row = Seed(new RecordingCommand(string.Empty), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().BeEmpty("the validating decorator short-circuits before the handler");
        var stored = await ReloadAsync(row.Id);
        stored.Attempts.Should().Be(1);
        stored.ProcessedOn.Should().BeNull();
        stored.DeadLetteredOn.Should().BeNull("one failed attempt of three is a retry, not a dead letter");
        stored.LastError.Should().Contain("Value is required.");
        stored.ClaimedUntil.Should().BeAfter(InternalCommandTestHarness.EpochUtc, "the row is parked for its backoff");
    }

    [Fact]
    public async Task Cycle_ARowScheduledInTheFuture_IsLeftAloneAndDrivesTheSmartWait()
    {
        var runAt = InternalCommandTestHarness.EpochUtc.AddMinutes(10);
        var row = Seed(new RecordingCommand("later"), runAt);
        var processor = CreateProcessor();

        var cycle = await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().BeEmpty();
        cycle.HasMoreDueWork.Should().BeFalse();
        cycle.EarliestUpcoming.Should().Be(runAt);
        var stored = await ReloadAsync(row.Id);
        stored.Attempts.Should().Be(0);
        stored.ClaimedBy.Should().BeNull();
    }

    [Fact]
    public async Task Cycle_ARowUnderAnotherReplicasUnexpiredLease_IsNotRun()
    {
        Seed(
            new RecordingCommand("claimed"),
            InternalCommandTestHarness.EpochUtc,
            claimedUntil: InternalCommandTestHarness.EpochUtc.AddMinutes(5),
            claimedBy: Guid.NewGuid());

        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().BeEmpty("the lease is what stops two replicas running one command");
    }

    [Fact]
    public async Task Cycle_ARowWhoseLeaseHasExpired_IsReclaimedAndRun()
    {
        Seed(
            new RecordingCommand("abandoned"),
            InternalCommandTestHarness.EpochUtc,
            claimedUntil: InternalCommandTestHarness.EpochUtc.AddMinutes(-1),
            claimedBy: Guid.NewGuid());

        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().ContainSingle("a dead replica's rows come back when its lease expires");
    }

    [Fact]
    public async Task Cycle_AHandlerReturningFailureOnItsLastAttempt_DeadLettersTheRow()
    {
        _log.Outcome = () => Result.Failure(Error.Validation("Test.Failed", "the work did not happen"));
        var row = Seed(new RecordingCommand("doomed"), InternalCommandTestHarness.EpochUtc, attempts: 2);
        var processor = CreateProcessor(maxAttempts: 3);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var stored = await ReloadAsync(row.Id);
        stored.Attempts.Should().Be(3);
        stored.DeadLetteredOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        stored.ProcessedOn.Should().BeNull();
        stored.LastError.Should().Contain("the work did not happen");
        stored.ClaimedBy.Should().BeNull("an abandoned row must not stay leased");
    }

    // A throttle that says "come back in an hour" is not a transient fault: retrying on the ordinary
    // backoff spends the whole attempt budget inside the closed window. The wait is honored past the
    // backoff ceiling (600 s here), and the longest one wins when several errors carry one.
    [Fact]
    public async Task Cycle_AFailureCarryingARetryAfter_ParksTheRowForThatLong()
    {
        var wait = TimeSpan.FromMinutes(60);
        _log.Outcome = () => Result.Failure(
        [
            Error.TooManyRequests("Test.Throttled", "slow down") with { RetryAfter = TimeSpan.FromMinutes(1) },
            Error.TooManyRequests("Test.Throttled", "slow down") with { RetryAfter = wait },
        ]);
        var row = Seed(new RecordingCommand("throttled"), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var stored = await ReloadAsync(row.Id);
        stored.Attempts.Should().Be(1, "a throttled attempt is still an attempt");
        stored.ClaimedUntil.Should().Be(InternalCommandTestHarness.EpochUtc.Add(wait));
    }

    [Fact]
    public async Task Cycle_ARetryAfterShorterThanTheBackoff_KeepsTheBackoff()
    {
        _log.Outcome = () => Result.Failure(
            Error.TooManyRequests("Test.Throttled", "slow down") with { RetryAfter = TimeSpan.FromSeconds(1) });
        var row = Seed(new RecordingCommand("throttled"), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        (await ReloadAsync(row.Id)).ClaimedUntil.Should().BeOnOrAfter(
            InternalCommandTestHarness.EpochUtc.AddSeconds(8), "the backoff base is 10 seconds, less at most 20% jitter");
    }

    [Fact]
    public async Task Cycle_ARetryAfterBeyondADay_IsCappedAtADay()
    {
        _log.Outcome = () => Result.Failure(
            Error.TooManyRequests("Test.Throttled", "slow down") with { RetryAfter = TimeSpan.FromDays(400) });
        var row = Seed(new RecordingCommand("throttled"), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        (await ReloadAsync(row.Id)).ClaimedUntil.Should().Be(InternalCommandTestHarness.EpochUtc.AddDays(1));
    }

    [Fact]
    public async Task Cycle_AHandlerThatThrowsOnItsLastAttempt_DeadLettersTheRowWithTheMessage()
    {
        _log.Throws = () => new InvalidOperationException("downstream exploded");
        var row = Seed(new RecordingCommand("doomed"), InternalCommandTestHarness.EpochUtc, attempts: 2);
        var processor = CreateProcessor(maxAttempts: 3);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var stored = await ReloadAsync(row.Id);
        stored.DeadLetteredOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        stored.LastError.Should().Be("downstream exploded");
    }

    [Fact]
    public async Task Cycle_AWrappedExceptionOnARetry_StoresTheInnerCauseInLastError()
    {
        // Store prod, 2026-11-01: SmtpException said only "Failure sending mail." and the server's
        // reply sat on InnerException, so 21 dead-lettered attempts recorded nothing useful.
        _log.Throws = () => new InvalidOperationException(
            "Failure sending mail.", new IOException("550 5.1.1 mailbox unavailable"));
        var row = Seed(new RecordingCommand("mail"), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor(maxAttempts: 3);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var stored = await ReloadAsync(row.Id);
        stored.DeadLetteredOn.Should().BeNull();
        stored.LastError.Should().Be("Failure sending mail. ---> IOException: 550 5.1.1 mailbox unavailable");
    }

    [Fact]
    public async Task Cycle_AWrappedExceptionOnTheLastAttempt_DeadLettersWithTheInnerCause()
    {
        _log.Throws = () => new InvalidOperationException(
            "Failure sending mail.", new IOException("550 5.1.1 mailbox unavailable"));
        var row = Seed(new RecordingCommand("mail"), InternalCommandTestHarness.EpochUtc, attempts: 2);
        var processor = CreateProcessor(maxAttempts: 3);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var stored = await ReloadAsync(row.Id);
        stored.DeadLetteredOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        stored.LastError.Should().Contain("IOException: 550 5.1.1 mailbox unavailable");
    }

    [Fact]
    public async Task Cycle_AThrowingAttempt_LogsOneWarningCarryingTheException()
    {
        var thrown = new InvalidOperationException("Failure sending mail.", new IOException("550 5.1.1"));
        _log.Throws = () => thrown;
        Seed(new RecordingCommand("mail"), InternalCommandTestHarness.EpochUtc);
        var logger = new RecordingLogger<InternalCommandProcessor>();
        var processor = CreateProcessor(maxAttempts: 3, logger: logger);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        logger.Entries.Where(e => e.Exception is not null).Should().ContainSingle()
            .Which.Should().Match<RecordingLogger<InternalCommandProcessor>.Entry>(e =>
                e.Level == LogLevel.Warning
                && e.Exception == thrown
                && e.Message.Contains("attempt 1 threw", StringComparison.Ordinal));
        logger.Entries.Should().ContainSingle(e => e.EventName == "LogAttemptFailed")
            .Which.Exception.Should().BeNull("the retry line stays in AppTraces");
    }

    [Fact]
    public async Task Cycle_ADeadLetterAfterAThrow_LogsTheDeadLetterLineWithoutAnException()
    {
        // An exception on this line would move it from AppTraces to AppExceptions, and Store's
        // dead-letter alert reads AppTraces only: attaching it would silence the page.
        _log.Throws = () => new InvalidOperationException("Failure sending mail.", new IOException("550 5.1.1"));
        Seed(new RecordingCommand("mail"), InternalCommandTestHarness.EpochUtc, attempts: 2);
        var logger = new RecordingLogger<InternalCommandProcessor>();
        var processor = CreateProcessor(maxAttempts: 3, logger: logger);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var deadLetter = logger.Entries.Should().ContainSingle(e => e.EventName == "LogAttemptsExhausted").Which;
        deadLetter.Level.Should().Be(LogLevel.Error);
        deadLetter.Exception.Should().BeNull();
        deadLetter.Message.Should().Contain("dead-lettered").And.Contain("550 5.1.1");
    }

    [Fact]
    public async Task Cycle_AResultFailure_LogsNoExceptionAtAll()
    {
        _log.Outcome = () => Result.Failure(Error.Validation("Test.Failed", "the work did not happen"));
        Seed(new RecordingCommand("doomed"), InternalCommandTestHarness.EpochUtc);
        var logger = new RecordingLogger<InternalCommandProcessor>();
        var processor = CreateProcessor(maxAttempts: 3, logger: logger);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        logger.Entries.Should().NotContain(e => e.Exception != null, "nothing was thrown");
    }

    [Fact]
    public async Task Cycle_ADeadLetteredRow_IsNeverClaimedAgain()
    {
        var row = Seed(new RecordingCommand("abandoned"), InternalCommandTestHarness.EpochUtc);
        var deadLetteredOn = InternalCommandTestHarness.EpochUtc.AddMinutes(-1);
        await _context.Set<InternalCommandMessage>()
            .Where(c => c.Id == row.Id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(c => c.DeadLetteredOn, (DateTime?)deadLetteredOn),
                TestContext.Current.CancellationToken);
        _context.ChangeTracker.Clear();

        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().BeEmpty();
    }

    // G4-3: the dead letter is the explicit DeadLetteredOn stamp, never a reading of Attempts
    // against a setting, so lowering MaxAttempts does not strand a row that is still pending.
    [Fact]
    public async Task Cycle_LoweringMaxAttemptsBelowAPendingRowsAttempts_StillRunsTheRow()
    {
        // Two attempts spent under an old budget of five; the host now allows only one.
        var row = Seed(new RecordingCommand("pending"), InternalCommandTestHarness.EpochUtc, attempts: 2);
        var processor = CreateProcessor(maxAttempts: 1);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().ContainSingle(
            "a row nobody dead-lettered is pending, and a pending row is run whatever MaxAttempts says now");
        (await ReloadAsync(row.Id)).ProcessedOn.Should().NotBeNull();
    }

    // M114: a payload that no longer deserializes dead-letters its row and the rest of the batch runs.
    [Fact]
    public async Task Cycle_ARowWhosePayloadCannotBeDeserialized_IsDeadLetteredAndTheBatchContinues()
    {
        var broken = Seed(new RecordingCommand("broken"), InternalCommandTestHarness.EpochUtc.AddSeconds(-10));
        var healthy = Seed(new RecordingCommand("healthy"), InternalCommandTestHarness.EpochUtc);
        await _context.Set<InternalCommandMessage>()
            .Where(c => c.Id == broken.Id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(c => c.Payload, "{\"Value\":"),
                TestContext.Current.CancellationToken);
        _context.ChangeTracker.Clear();

        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var storedBroken = await ReloadAsync(broken.Id);
        storedBroken.DeadLetteredOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        storedBroken.LastError.Should().Contain("deserialized");
        storedBroken.ClaimedBy.Should().BeNull();
        _log.Executions.Should().ContainSingle().Which.Value.Should().Be("healthy");
        var storedHealthy = await ReloadAsync(healthy.Id);
        storedHealthy.ProcessedOn.Should().Be(InternalCommandTestHarness.EpochUtc);
    }

    [Fact]
    public async Task Cycle_ARowWhosePayloadCannotBeDeserialized_LogsTheDeadLetterErrorLine()
    {
        var broken = Seed(new RecordingCommand("broken"), InternalCommandTestHarness.EpochUtc);
        await _context.Set<InternalCommandMessage>()
            .Where(c => c.Id == broken.Id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(c => c.Payload, "{\"Value\":"),
                TestContext.Current.CancellationToken);
        _context.ChangeTracker.Clear();
        var logger = new RecordingLogger<InternalCommandProcessor>();

        await CreateProcessor(logger: logger).ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        // The dead-letter alert reads Error lines that say "dead-lettered", from the traces table: an
        // attached exception would store the line with the exceptions instead.
        var deadLetter = logger.Entries.Should().ContainSingle(
            e => e.Level == LogLevel.Error,
            "a dead letter pages whatever made it one").Which;
        deadLetter.Message.Should().Contain("dead-lettered").And.Contain(broken.Id.ToString());
        deadLetter.Exception.Should().BeNull();
    }

    // M116: the lease is renewed and re-checked row by row, so a row another replica took over while
    // an earlier row of the batch was running is not run a second time.
    [Fact]
    public async Task Cycle_ARowAnotherReplicaReclaimedMidBatch_IsNotRun()
    {
        var first = Seed(new RecordingCommand("first"), InternalCommandTestHarness.EpochUtc.AddSeconds(-10));
        var second = Seed(new RecordingCommand("second"), InternalCommandTestHarness.EpochUtc);
        var foreignReplica = Guid.NewGuid();
        _log.OnExecuted = async command =>
        {
            if (command.Value == "first")
            {
                await _context.Set<InternalCommandMessage>()
                    .Where(c => c.Id == second.Id)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(c => c.ClaimedBy, foreignReplica)
                            .SetProperty(c => c.ClaimedUntil, InternalCommandTestHarness.EpochUtc.AddMinutes(5)),
                        TestContext.Current.CancellationToken);
            }
        };

        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().ContainSingle().Which.Value.Should().Be("first");
        var storedFirst = await ReloadAsync(first.Id);
        storedFirst.ProcessedOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        var storedSecond = await ReloadAsync(second.Id);
        storedSecond.ClaimedBy.Should().Be(foreignReplica);
        storedSecond.ProcessedOn.Should().BeNull();
    }

    [Fact]
    public async Task Cycle_ARowWhoseCommandTypeCannotBeResolved_IsDeadLetteredImmediately()
    {
        var row = Seed(new RecordingCommand("orphan"), InternalCommandTestHarness.EpochUtc);
        await _context.Set<InternalCommandMessage>()
            .Where(c => c.Id == row.Id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(c => c.CommandType, "Retired.Command, Retired.Assembly"),
                TestContext.Current.CancellationToken);
        _context.ChangeTracker.Clear();

        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var stored = await ReloadAsync(row.Id);
        stored.DeadLetteredOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        stored.LastError.Should().Contain("Cannot resolve command type");
    }

    [Fact]
    public async Task Cycle_ACommandWithNoRegisteredHandler_IsDeadLetteredImmediately()
    {
        var row = Seed(new RecordingCommand("unhandled"), InternalCommandTestHarness.EpochUtc);

        // No handler registration at all: the deployment fact the processor must report rather than
        // retry until the attempt budget runs out.
        var processor = CreateProcessor(registerHandler: false);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var stored = await ReloadAsync(row.Id);
        stored.DeadLetteredOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        stored.LastError.Should().Contain("No command handler is registered");
    }

    [Fact]
    public async Task Cycle_ARowCarryingAPrincipal_RestoresItForTheExecution()
    {
        var scheduler = InternalCommandTestHarness.CreateScheduler(
            _context,
            InternalCommandTestHarness.Settings(),
            _clock,
            Mock.Of<IInternalCommandSignal>(),
            new StubCurrentUserService(7, ["Admin", "Manager"]));

        await scheduler.ScheduleAsync(new RecordingCommand("as-user"), runAt: null, TestContext.Current.CancellationToken);
        _context.ChangeTracker.Clear();

        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var execution = _log.Executions.Should().ContainSingle().Subject;
        execution.UserId.Should().Be(7);
        execution.Roles.Should().Equal("Admin", "Manager");
    }

    [Fact]
    public async Task Cycle_ExecutesTheCommandUnderTheInternalCommandExecutionMarker()
    {
        // A handler one command type serves inline AND deferred (the email-confirmation send) reads
        // the marker to report a transient failure only on the durable path, so the row retries.
        bool? activeDuringExecution = null;
        _log.OnExecuted = _ =>
        {
            activeDuringExecution = InternalCommandExecution.IsActive;
            return Task.CompletedTask;
        };
        _ = Seed(new RecordingCommand("marker"), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        activeDuringExecution.Should().BeTrue("the processor marks the flow around every dispatch");
        InternalCommandExecution.IsActive.Should().BeFalse("the marker does not leak past the dispatch");
    }

    // L181: a command the inline caller was authorized for ONLY through a Permission claim must pass
    // the same gate when it runs deferred, so the row has to carry the claim and the restore rebuild it.
    [Fact]
    public async Task Cycle_ACommandGrantedOnlyByAPermissionClaim_PassesTheSameGateDeferred()
    {
        var inlineUser = new DeferredPermissionGate.FixedCurrentUserService(DeferredPermissionGate.ClaimOnlyPrincipal(7));
        (await DeferredPermissionGate.EvaluateAsync(inlineUser)).IsSuccess.Should().BeTrue(
            "control: the inline request is authorized by the claim alone");

        var scheduler = InternalCommandTestHarness.CreateScheduler(
            _context,
            InternalCommandTestHarness.Settings(),
            _clock,
            Mock.Of<IInternalCommandSignal>(),
            inlineUser);
        await scheduler.ScheduleAsync(new DeferredPermissionGate.GatedCommand("deferred"), runAt: null, TestContext.Current.CancellationToken);
        _context.ChangeTracker.Clear();

        var handler = new DeferredPermissionGate.GatedCommandHandler();
        (InternalCommandProcessor processor, ServiceProvider provider) = InternalCommandTestHarness.CreateProcessor(
            _context,
            InternalCommandTestHarness.Settings(),
            _clock,
            collection => collection.AddScoped(sp => DeferredPermissionGate.Decorate(
                handler,
                sp.GetRequiredService<MMCA.Common.Application.Interfaces.Infrastructure.Auth.ICurrentUserService>())));
        _providers.Add(provider);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        handler.Executions.Should().Be(1, "the restored principal must carry the claim the inline gate granted on");
        var row = await _context.Set<InternalCommandMessage>().AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        row.LastError.Should().BeNull();
        row.ProcessedOn.Should().NotBeNull();
    }

    [Fact]
    public async Task Cycle_ARowScheduledWithNoUser_ExecutesAnonymously()
    {
        Seed(new RecordingCommand("system"), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var execution = _log.Executions.Should().ContainSingle().Subject;
        execution.UserId.Should().BeNull("a system-scheduled command must not invent an identity");
        execution.Roles.Should().BeEmpty();
    }

    [Fact]
    public async Task Cycle_AFullBatchThatMadeProgress_ReportsMoreDueWork()
    {
        Seed(new RecordingCommand("one"), InternalCommandTestHarness.EpochUtc);
        Seed(new RecordingCommand("two"), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor(batchSize: 2);

        var cycle = await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        cycle.HasMoreDueWork.Should().BeTrue();
        _log.Executions.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 40)]
    public void ComputeRetryBackoffSeconds_DoublesPerAttemptWithinTheJitterBand(int attempts, double unjittered)
    {
        var processor = CreateProcessor();

        var backoff = processor.ComputeRetryBackoffSeconds(attempts);

        backoff.Should().BeInRange(unjittered * 0.8, unjittered * 1.2);
    }

    [Fact]
    public void ComputeRetryBackoffSeconds_IsCappedAtTheConfiguredCeiling()
    {
        var processor = CreateProcessor(maxAttempts: 20, maxRetryBackoffSeconds: 60);

        processor.ComputeRetryBackoffSeconds(19).Should().Be(60);
    }

    [Fact]
    public void ComputeWaitTime_NothingUpcoming_WaitsThePollingInterval()
    {
        var wait = PollingLoop.ComputeWaitTime(
            null, InternalCommandTestHarness.EpochUtc, TimeSpan.Zero, TimeSpan.FromSeconds(30));

        wait.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ComputeWaitTime_ARowDueSooner_WaitsOnlyUntilJustAfterThen()
    {
        var wait = PollingLoop.ComputeWaitTime(
            InternalCommandTestHarness.EpochUtc.AddSeconds(5),
            InternalCommandTestHarness.EpochUtc,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(30));

        wait.Should().Be(TimeSpan.FromSeconds(5) + PollingLoop.ReadinessMargin);
    }

    [Fact]
    public void ComputeWaitTime_ARowDueInUnderASecond_IsNotPushedToTheOneSecondFloor()
    {
        var wait = PollingLoop.ComputeWaitTime(
            InternalCommandTestHarness.EpochUtc.AddMilliseconds(200),
            InternalCommandTestHarness.EpochUtc,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(30));

        wait.Should().Be(TimeSpan.FromMilliseconds(200) + PollingLoop.ReadinessMargin);
    }

    [Fact]
    public void ComputeWaitTime_AnOverdueRow_IsFlooredAtOneSecond()
    {
        var wait = PollingLoop.ComputeWaitTime(
            InternalCommandTestHarness.EpochUtc.AddSeconds(-60),
            InternalCommandTestHarness.EpochUtc,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(30));

        wait.Should().Be(TimeSpan.FromSeconds(1));
    }

    private InternalCommandMessage Seed(
        RecordingCommand command,
        DateTime scheduledOn,
        int attempts = 0,
        DateTime? claimedUntil = null,
        Guid? claimedBy = null)
    {
        var row = InternalCommandTestHarness.Seed(_context, command, scheduledOn, attempts, claimedUntil, claimedBy);
        _context.ChangeTracker.Clear();
        return row;
    }

    private Task<InternalCommandMessage> ReloadAsync(Guid id)
    {
        _context.ChangeTracker.Clear();
        return _context.Set<InternalCommandMessage>().AsNoTracking()
            .SingleAsync(c => c.Id == id, TestContext.Current.CancellationToken);
    }

    private InternalCommandProcessor CreateProcessor(
        int maxAttempts = 3,
        int batchSize = 50,
        int maxRetryBackoffSeconds = 600,
        bool registerHandler = true,
        ILogger<InternalCommandProcessor>? logger = null)
    {
        (InternalCommandProcessor processor, ServiceProvider services) = InternalCommandTestHarness.CreateProcessor(
            _context,
            InternalCommandTestHarness.Settings(
                maxAttempts: maxAttempts, batchSize: batchSize, maxRetryBackoffSeconds: maxRetryBackoffSeconds),
            _clock,
            registerHandler
                ? services => InternalCommandTestHarness.AddRecordingCommandPipeline(services, _log)
                : null,
            logger);

        _providers.Add(services);
        return processor;
    }

    // ---------------------------------------------------------------------------------------------
    // Webhook delivery lane, Phase 1 (design-webhook-lane.md 1(c)): additions only. Every test above
    // is the equivalence suite for L1.2 and runs unchanged, with no lane registered.
    // ---------------------------------------------------------------------------------------------

    // L1.2 and the equivalence argument, point 3: with no InternalCommandLaneOwnership registered, the fetch
    // and the count of a full batch filter on nothing but the pending predicate. The SELECT list
    // projects every column, so it is the WHERE clause that must not mention CommandType.
    // DESIGN-QUESTION: 1(c) says "no statement before the claim mentions CommandType"; read literally
    // that fails today, because the fetch selects the CommandType column.
    [Fact]
    public async Task Cycle_NoLaneRegistered_FetchAndCountCarryNoCommandTypePredicate()
    {
        Seed(new RecordingCommand("one"), InternalCommandTestHarness.EpochUtc);
        Seed(new RecordingCommand("two"), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessor(batchSize: 2);
        using var recorder = new EfCommandRecorder(_context);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var beforeClaim = recorder.Commands.TakeWhile(sql => !EfCommandRecorder.IsUpdate(sql)).ToList();
        beforeClaim.Should().HaveCount(2, "a full batch runs the fetch and then the count before it claims");
        beforeClaim.Should().AllSatisfy(sql =>
            EfCommandRecorder.WhereClause(sql).Should().NotContain("CommandType", "no lane is registered, so nothing is excluded"));
        _log.Executions.Should().HaveCount(2);
    }

    // L1.2, L1.20: without a lane a delivery row is just another internal command to the shared loop.
    [Fact]
    public async Task Cycle_NoLaneRegistered_RunsADeliveryRowInTheSharedLoop()
    {
        var deliveries = new List<DeliverWebhookInternalCommand>();
        var row = SeedAny(NewDelivery(), InternalCommandTestHarness.EpochUtc);
        var processor = CreateProcessorWith(services =>
            services.AddScoped<ICommandHandler<DeliverWebhookInternalCommand, Result>>(_ => new RecordingDeliveryHandler(deliveries)));

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        deliveries.Should().ContainSingle("the shared loop runs delivery rows when no lane exists");
        var stored = await ReloadAsync(row.Id);
        stored.ProcessedOn.Should().Be(InternalCommandTestHarness.EpochUtc);
    }

    // L1.3: with a lane registered, the shared fetch and count gain exactly the CommandType predicate.
    // Two delivery rows at the head of a batch of two would fill the whole window without it (option
    // A' in the design); with it, the two shared rows behind them run, in ScheduledOn order.
    [Fact]
    public async Task Cycle_LaneRegistered_SkipsLaneRowsAndRunsTheRest_InScheduledOrder()
    {
        var deliveries = new List<DeliverWebhookInternalCommand>();
        var headA = SeedAny(NewDelivery(), InternalCommandTestHarness.EpochUtc.AddSeconds(-40));
        var headB = SeedAny(NewDelivery(), InternalCommandTestHarness.EpochUtc.AddSeconds(-35));
        Seed(new RecordingCommand("second"), InternalCommandTestHarness.EpochUtc.AddSeconds(-10));
        Seed(new RecordingCommand("first"), InternalCommandTestHarness.EpochUtc.AddSeconds(-30));
        var processor = CreateProcessorWith(
            services =>
            {
                services.AddSingleton(new InternalCommandLaneOwnership("webhooks", DeliveryCommandType));
                services.AddScoped<ICommandHandler<DeliverWebhookInternalCommand, Result>>(_ => new RecordingDeliveryHandler(deliveries));
            },
            batchSize: 2);
        using var recorder = new EfCommandRecorder(_context);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Select(e => e.Value).Should().Equal("first", "second");
        deliveries.Should().BeEmpty("delivery rows belong to the lane");
        foreach (var head in new[] { headA, headB })
        {
            var stored = await ReloadAsync(head.Id);
            stored.Attempts.Should().Be(0);
            stored.ClaimedBy.Should().BeNull("the shared loop does not even claim a lane row");
        }

        var beforeClaim = recorder.Commands.TakeWhile(sql => !EfCommandRecorder.IsUpdate(sql)).ToList();
        beforeClaim.Should().HaveCount(2, "the fetch and the count of a full batch");
        beforeClaim.Should().AllSatisfy(sql =>
            EfCommandRecorder.WhereClause(sql).Should().Contain("CommandType", "the one guarded predicate"));
    }

    // L1.3: with a lane registered, the shared depth gauge describes shared rows only. A full batch of
    // two pays for the count, which sees the three shared rows and none of the three delivery rows.
    [Fact]
    public async Task Cycle_LaneRegistered_PendingDepthCountsSharedRowsOnly()
    {
        for (var index = 0; index < 3; index++)
        {
            SeedAny(NewDelivery(), InternalCommandTestHarness.EpochUtc.AddSeconds(-60 + index));
            Seed(new RecordingCommand(string.Create(CultureInfo.InvariantCulture, $"shared-{index}")), InternalCommandTestHarness.EpochUtc.AddSeconds(-30 + index));
        }

        var processor = CreateProcessorWith(
            services => services.AddSingleton(new InternalCommandLaneOwnership("webhooks", DeliveryCommandType)),
            batchSize: 2);
        using var meters = new InternalCommandMeterRecorder();

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);
        meters.RecordObservableInstruments();

        meters.For("internal_commands.pending.depth").Should().ContainSingle()
            .Which.Value.Should().Be(3, "the delivery rows are the lane's backlog, not the shared queue's");
    }

    private static string DeliveryCommandType { get; } =
        InternalCommandNameResolver.GetStorageName(typeof(DeliverWebhookInternalCommand));

    private static DeliverWebhookInternalCommand NewDelivery() =>
        new(Guid.NewGuid(), Guid.NewGuid(), "probe.happened", Guid.NewGuid(), InternalCommandTestHarness.EpochUtc, "{}");

    private InternalCommandMessage SeedAny(IInternalCommand command, DateTime scheduledOn)
    {
        var row = InternalCommandTestHarness.Seed(_context, command, scheduledOn);
        _context.ChangeTracker.Clear();
        return row;
    }

    private InternalCommandProcessor CreateProcessorWith(Action<IServiceCollection> configure, int batchSize = 50)
    {
        (InternalCommandProcessor processor, ServiceProvider services) = InternalCommandTestHarness.CreateProcessor(
            _context,
            InternalCommandTestHarness.Settings(batchSize: batchSize),
            _clock,
            collection =>
            {
                InternalCommandTestHarness.AddRecordingCommandPipeline(collection, _log);
                configure(collection);
            });

        _providers.Add(services);
        return processor;
    }

    /// <summary>Stands in for the delivery handler: records the command and succeeds without a request.</summary>
    private sealed class RecordingDeliveryHandler(List<DeliverWebhookInternalCommand> deliveries)
        : ICommandHandler<DeliverWebhookInternalCommand, Result>
    {
        public Task<Result> HandleAsync(DeliverWebhookInternalCommand command, CancellationToken cancellationToken = default)
        {
            deliveries.Add(command);
            return Task.FromResult(Result.Success());
        }
    }
}

/// <summary>Keeps <see cref="InternalCommandProcessorTests"/> out of the parallel run (process-wide depth gauge).</summary>
[CollectionDefinition(nameof(InternalCommandProcessorTests), DisableParallelization = true)]
public sealed class InternalCommandProcessorTestsCollection;
