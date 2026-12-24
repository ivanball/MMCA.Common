using AwesomeAssertions;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Inbox.Crash;

/// <summary>
/// ADR-021 promises at-least-once delivery: a message is marked processed only once its handler's work
/// is durable. A <c>ScopedIntegrationEventHandlerBase</c> handler stages its inbox row in its own unit of
/// work, and when that unit spans several databases the writes are separate, so their ORDER is the
/// promise: the database holding the inbox row goes last. These tests kill the process between two of
/// the writes (<see cref="CrashPoint"/>), restart the service on what was durable at that instant, and
/// deliver the message again.
/// </summary>
public sealed class InboxCrashOrderTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly List<ConsumerDatabases> _files = [];

    public void Dispose() => _files.ForEach(f => f.Delete());

    // -- The inbox in one database, the handler's order in another --
    [Theory]
    [InlineData(HandlerSave.Async, CrashMoment.Save)]
    [InlineData(HandlerSave.Sync, CrashMoment.Save)]
    [InlineData(HandlerSave.Transaction, CrashMoment.Commit)]
    public async Task CrashBetweenTheTwoDatabases_LeavesTheMessageUnmarked_AndTheRedeliveryRunsTheHandler(
        HandlerSave save,
        CrashMoment moment)
    {
        var message = new ConsumerProcess.PlaceOrder(WithCustomer: false);

        var afterCrash = await CrashAsync(ConsumerDatabases.Separate(), save, message, moment, contextNumber: 2);

        await using var restarted = new ConsumerProcess(afterCrash, save);
        (await restarted.ReadAsync(message.MessageId)).InboxRows.Should().Be(
            0, "the process died with one database written, so a mark there means the order is lost for good");

        await restarted.DeliverAsync(message);

        restarted.Handler.Invocations.Should().Be(1, "an unmarked message comes again");
        (await restarted.ReadAsync(message.MessageId)).Should().Be(new Durable(Orders: 1, Customers: 0, InboxRows: 1));
    }

    // -- A third database, which a domain event handler reaches while the others are being saved --
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task CrashBeforeAnyDatabaseADomainEventHandlerAdded_LeavesTheMessageUnmarked(int contextNumber)
    {
        var message = new ConsumerProcess.PlaceOrder(WithCustomer: true);

        var afterCrash = await CrashAsync(ConsumerDatabases.Separate(), HandlerSave.Async, message, CrashMoment.Save, contextNumber);

        await using var restarted = new ConsumerProcess(afterCrash, HandlerSave.Async);
        (await restarted.ReadAsync(message.MessageId)).InboxRows.Should().Be(
            0, "the process died with a database still unwritten, so the inbox's must be the unwritten one");

        await restarted.DeliverAsync(message);

        restarted.Handler.Invocations.Should().Be(1, "an unmarked message comes again");
        (await restarted.ReadAsync(message.MessageId)).Should().Be(new Durable(Orders: 1, Customers: 1, InboxRows: 1));
    }

    // -- Controls: green before the order changes, and they must stay green --
    [Theory]
    [InlineData(HandlerSave.Async, CrashMoment.Save)]
    [InlineData(HandlerSave.Sync, CrashMoment.Save)]
    [InlineData(HandlerSave.Transaction, CrashMoment.Commit)]
    public async Task CrashBeforeTheFirstDatabase_LeavesNothing_AndTheRedeliveryRunsTheHandler(HandlerSave save, CrashMoment moment)
    {
        var message = new ConsumerProcess.PlaceOrder(WithCustomer: false);

        var afterCrash = await CrashAsync(ConsumerDatabases.Separate(), save, message, moment, contextNumber: 1);

        await using var restarted = new ConsumerProcess(afterCrash, save);
        (await restarted.ReadAsync(message.MessageId)).Should().Be(new Durable(0, 0, 0));

        await restarted.DeliverAsync(message);

        (await restarted.ReadAsync(message.MessageId)).Should().Be(new Durable(Orders: 1, Customers: 0, InboxRows: 1));
    }

    [Theory]
    [InlineData(HandlerSave.Async)]
    [InlineData(HandlerSave.Sync)]
    [InlineData(HandlerSave.Transaction)]
    public Task NoCrash_TheSecondDeliverySkipsTheHandler(HandlerSave save) =>
        DeliverTwiceAndExpectOneRunAsync(ConsumerDatabases.Separate(), save, withCustomer: false);

    [Fact]
    public Task NoCrash_WithADatabaseADomainEventHandlerAdded_TheSecondDeliverySkipsTheHandler() =>
        DeliverTwiceAndExpectOneRunAsync(ConsumerDatabases.Separate(), HandlerSave.Async, withCustomer: true);

    // The event is raised by an aggregate that shares the inbox's database, so the customer's context
    // appears only once the last context is saving. It must still be saved.
    [Fact]
    public Task NoCrash_EventRaisedInTheInboxsOwnDatabase_StillSavesTheDatabaseItsHandlerAdds() =>
        DeliverTwiceAndExpectOneRunAsync(ConsumerDatabases.InboxWithOrders(), HandlerSave.Async, withCustomer: true);

    [Theory]
    [InlineData(HandlerSave.Async)]
    [InlineData(HandlerSave.Sync)]
    [InlineData(HandlerSave.Transaction)]
    public Task SingleDatabase_TheSecondDeliverySkipsTheHandler(HandlerSave save) =>
        DeliverTwiceAndExpectOneRunAsync(ConsumerDatabases.InboxWithOrders(), save, withCustomer: false);

    [Theory]
    [InlineData(HandlerSave.Async, CrashMoment.Save)]
    [InlineData(HandlerSave.Transaction, CrashMoment.Commit)]
    public async Task SingleDatabase_HasOneWrite_SoACrashThereLeavesNothing(HandlerSave save, CrashMoment moment)
    {
        var message = new ConsumerProcess.PlaceOrder(WithCustomer: false);

        var afterCrash = await CrashAsync(ConsumerDatabases.InboxWithOrders(), save, message, moment, contextNumber: 1);

        await using var restarted = new ConsumerProcess(afterCrash, save);
        (await restarted.ReadAsync(message.MessageId)).Should().Be(new Durable(0, 0, 0), "the row and the order commit together or not at all");
    }

    private async Task DeliverTwiceAndExpectOneRunAsync(ConsumerDatabases files, HandlerSave save, bool withCustomer)
    {
        _files.Add(files);
        var message = new ConsumerProcess.PlaceOrder(withCustomer);
        await using var process = new ConsumerProcess(files, save);
        await process.CreateDatabasesAsync();

        await process.DeliverAsync(message);
        await process.DeliverAsync(message);

        process.Handler.Invocations.Should().Be(1, "the first delivery marked the message");
        (await process.ReadAsync(message.MessageId)).Should().Be(new Durable(Orders: 1, Customers: withCustomer ? 1 : 0, InboxRows: 1));
    }

    /// <summary>Delivers the message in a process that dies on the way, and returns what was durable at that instant.</summary>
    private async Task<ConsumerDatabases> CrashAsync(
        ConsumerDatabases files,
        HandlerSave save,
        ConsumerProcess.PlaceOrder message,
        CrashMoment moment,
        int contextNumber)
    {
        _files.Add(files);
        await using (var setup = new ConsumerProcess(files, save))
        {
            await setup.CreateDatabasesAsync();
        }

        ConsumerDatabases? image = null;
        var crash = new CrashPoint(moment, contextNumber, () => image = files.Copy());
        await using var process = new ConsumerProcess(files, save, crash);

        // On its own thread, because a crash in a synchronous write stops the thread it happens on.
        var delivery = Task.Run(() => process.DeliverAsync(message));
        var first = await Task.WhenAny(crash.Died, delivery).WaitAsync(Patience, TestContext.Current.CancellationToken);
        crash.Release();

        if (first == delivery)
        {
            await delivery;
            throw new InvalidOperationException("The delivery finished without reaching the crash point.");
        }

        // The dead process may only unwind now: what it does from here on touches files nobody reads again.
        await delivery.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)
            .WaitAsync(Patience, TestContext.Current.CancellationToken);

        _files.Add(image!);
        return image!;
    }
}
