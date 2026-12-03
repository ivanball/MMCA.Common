using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands.Processing;

/// <summary>
/// NTF-2: after the processor dead-letters a command it runs the command type's
/// <see cref="IInternalCommandDeadLetterHandler{TCommand}"/> registrations once, best-effort, so the
/// feature that scheduled the command can record that the work was abandoned.
/// </summary>
public sealed class InternalCommandDeadLetterCallbackTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly InternalCommandTestHarness.InternalCommandTestContext _context;
    private readonly FakeTimeProvider _clock = new(InternalCommandTestHarness.Epoch);
    private readonly ExecutionLog _log = new();
    private readonly List<ServiceProvider> _providers = [];
    private readonly List<(RecordingCommand Command, InternalCommandDeadLetterNotice Notice)> _notified = [];

    public InternalCommandDeadLetterCallbackTests()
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
    public async Task Cycle_ACommandDeadLetteredOnItsLastAttempt_RunsItsCallbackOnceWithTheNotice()
    {
        _log.Outcome = () => Result.Failure(Error.Validation("Test.Failed", "the work did not happen"));
        var row = Seed(new RecordingCommand("doomed"), attempts: 2);
        var processor = CreateProcessor(services => services.AddScoped<IInternalCommandDeadLetterHandler<RecordingCommand>>(_ => new RecordingCallback(_notified)));

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var (command, notice) = _notified.Should().ContainSingle().Subject;
        command.Value.Should().Be("doomed");
        notice.CommandId.Should().Be(row.Id);
        notice.Reason.Should().Be("attempts_exhausted");
        notice.Attempts.Should().Be(3);
        notice.Error.Should().Contain("the work did not happen");
    }

    [Fact]
    public async Task Cycle_AFailedAttemptThatWillRetry_RunsNoCallback()
    {
        _log.Outcome = () => Result.Failure(Error.Validation("Test.Failed", "not yet"));
        Seed(new RecordingCommand("retried"));
        var processor = CreateProcessor(services => services.AddScoped<IInternalCommandDeadLetterHandler<RecordingCommand>>(_ => new RecordingCallback(_notified)));

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _notified.Should().BeEmpty();
    }

    [Fact]
    public async Task Cycle_ACommandWithNoHandler_RunsItsCallbackWithTheHandlerMissingReason()
    {
        Seed(new RecordingCommand("unhandled"));
        var processor = CreateProcessor(
            services => services.AddScoped<IInternalCommandDeadLetterHandler<RecordingCommand>>(_ => new RecordingCallback(_notified)),
            registerPipeline: false);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _notified.Should().ContainSingle().Which.Notice.Reason.Should().Be("handler_missing");
    }

    [Fact]
    public async Task Cycle_ARowWhosePayloadCannotBeDeserialized_RunsNoCallback()
    {
        var row = Seed(new RecordingCommand("broken"));
        await _context.Set<InternalCommandMessage>()
            .Where(c => c.Id == row.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Payload, "{\"Value\":"), TestContext.Current.CancellationToken);
        _context.ChangeTracker.Clear();
        var processor = CreateProcessor(services => services.AddScoped<IInternalCommandDeadLetterHandler<RecordingCommand>>(_ => new RecordingCallback(_notified)));

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        (await ReloadAsync(row.Id)).DeadLetteredOn.Should().NotBeNull();
        _notified.Should().BeEmpty("there is no typed command to hand over");
    }

    [Fact]
    public async Task Cycle_ACallbackThatThrows_LeavesTheRowDeadLettered_AndTheOtherCallbacksStillRun()
    {
        _log.Throws = () => new InvalidOperationException("downstream exploded");
        var row = Seed(new RecordingCommand("doomed"), attempts: 2);
        var processor = CreateProcessor(services =>
        {
            services.AddScoped<IInternalCommandDeadLetterHandler<RecordingCommand>>(_ => new ThrowingCallback());
            services.AddScoped<IInternalCommandDeadLetterHandler<RecordingCommand>>(_ => new RecordingCallback(_notified));
        });

        Func<Task> cycle = () => processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        await cycle.Should().NotThrowAsync("the callback is best-effort after the stamp");
        var stored = await ReloadAsync(row.Id);
        stored.DeadLetteredOn.Should().Be(InternalCommandTestHarness.EpochUtc);
        stored.LastError.Should().Be("downstream exploded");
        _notified.Should().ContainSingle();
    }

    private InternalCommandMessage Seed(RecordingCommand command, int attempts = 0)
    {
        var row = InternalCommandTestHarness.Seed(_context, command, InternalCommandTestHarness.EpochUtc, attempts, claimedUntil: null, claimedBy: null);
        _context.ChangeTracker.Clear();
        return row;
    }

    private Task<InternalCommandMessage> ReloadAsync(Guid id)
    {
        _context.ChangeTracker.Clear();
        return _context.Set<InternalCommandMessage>().AsNoTracking()
            .SingleAsync(c => c.Id == id, TestContext.Current.CancellationToken);
    }

    private InternalCommandProcessor CreateProcessor(Action<IServiceCollection> configure, bool registerPipeline = true)
    {
        (InternalCommandProcessor processor, ServiceProvider services) = InternalCommandTestHarness.CreateProcessor(
            _context,
            InternalCommandTestHarness.Settings(maxAttempts: 3),
            _clock,
            collection =>
            {
                if (registerPipeline)
                {
                    InternalCommandTestHarness.AddRecordingCommandPipeline(collection, _log);
                }

                configure(collection);
            });

        _providers.Add(services);
        return processor;
    }

    private sealed class RecordingCallback(List<(RecordingCommand Command, InternalCommandDeadLetterNotice Notice)> notified)
        : IInternalCommandDeadLetterHandler<RecordingCommand>
    {
        public Task HandleAsync(RecordingCommand command, InternalCommandDeadLetterNotice notice, CancellationToken cancellationToken = default)
        {
            notified.Add((command, notice));
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingCallback : IInternalCommandDeadLetterHandler<RecordingCommand>
    {
        public Task HandleAsync(RecordingCommand command, InternalCommandDeadLetterNotice notice, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("callback failed");
    }
}
