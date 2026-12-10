using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Tests.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Tests.TestDoubles;

namespace MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands.Processing;

/// <summary>
/// STRIDE-S-001/T-001 on the internal-command hop: a row the application writes is signed on save and
/// runs as its user; a row written or altered in the table directly runs with no user and no tenant
/// once signing is enforced; and the rollout pass signs rows queued before the upgrade while the
/// grace window is open.
/// </summary>
[Collection(nameof(InternalCommandProcessorTests))]
public sealed class InternalCommandOriginSigningTests : IDisposable
{
    private static readonly InternalCommandOrigin Admin42 = new(42, "Admin", "[\"orders.write\"]", "tenant-a", "corr-1", null, null, null);

    private readonly SqliteConnection _connection;
    private readonly FakeTimeProvider _clock = new(InternalCommandTestHarness.Epoch);
    private readonly ExecutionLog _log = new();
    private readonly List<IDisposable> _disposables = [];

    public InternalCommandOriginSigningTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _connection.Dispose();
    }

    [Fact]
    public async Task ARowTheApplicationWrites_IsSigned_AndRunsAsItsUser()
    {
        var (signer, settings) = Signing();
        var context = Context(signer);
        var row = Add(context, Admin42);

        var stored = await ReloadAsync(context, row.Id);
        OriginClaims.Parse(stored.UserPermissions).Signature.Should().StartWith("v1.a.");

        await Processor(context, signer, settings).ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var execution = _log.Executions.Should().ContainSingle().Subject;
        execution.UserId.Should().Be(42);
        execution.Roles.Should().Equal("Admin");
        execution.TenantId.Should().Be("tenant-a");
    }

    [Fact]
    public async Task ARowWhoseIdentityWasAlteredInTheTable_RunsWithNoUserAndNoTenant()
    {
        var (signer, settings) = Signing();
        var context = Context(signer);
        var row = Add(context, Admin42);
        await context.Set<InternalCommandMessage>().Where(c => c.Id == row.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.UserRoles, "Admin,SuperAdmin"), TestContext.Current.CancellationToken);

        await Processor(context, signer, settings).ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        var execution = _log.Executions.Should().ContainSingle().Subject;
        execution.UserId.Should().BeNull("an altered origin must never run as the identity it claims");
        execution.Roles.Should().BeEmpty();
        execution.TenantId.Should().BeNull();
    }

    [Fact]
    public async Task AnUnsignedRowInsertedDirectly_RunsWithNoUserUnderEnforcement()
    {
        var (signer, settings) = Signing();
        Add(Context(signer: null), Admin42);

        await Processor(Context(signer), signer, settings).ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().ContainSingle().Which.UserId.Should().BeNull();
    }

    [Fact]
    public async Task AnUnsignedRow_StillRunsAsItsUserUnderPermissive()
    {
        var (signer, settings) = Signing(OriginSigningMode.Permissive);
        Add(Context(signer: null), Admin42);

        await Processor(Context(signer), signer, settings).ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().ContainSingle().Which.UserId.Should().Be(42);
    }

    [Fact]
    public async Task InsideTheGraceWindow_RowsDueAfterTheCutoffAreSigned_SoTheyStillRunAsTheirUserOnceEnforced()
    {
        var cutoff = InternalCommandTestHarness.Epoch.AddHours(24);
        var (signer, settings) = Signing(enforceAfter: cutoff);
        var legacy = Context(signer: null);
        var dueBefore = Add(legacy, Admin42, InternalCommandTestHarness.EpochUtc);
        var dueAfter = Add(legacy, Admin42, cutoff.UtcDateTime.AddMinutes(5));
        var context = Context(signer);
        var processor = Processor(context, signer, settings);

        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().ContainSingle("only the row due now runs").Which.UserId.Should().Be(42, "the grace window tolerates it");
        OriginClaims.Parse((await ReloadAsync(context, dueAfter.Id)).UserPermissions).Signature.Should().NotBeNull();
        OriginClaims.Parse((await ReloadAsync(context, dueBefore.Id)).UserPermissions).Signature
            .Should().BeNull("a row that drains inside the window needs no signature");

        _clock.SetUtcNow(cutoff.AddMinutes(10));
        await processor.ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        _log.Executions.Should().HaveCount(2);
        _log.Executions[1].UserId.Should().Be(42, "the pass signed it before enforcement started");
    }

    [Fact]
    public async Task AfterTheCutoff_NoRowIsSignedByThePass()
    {
        var cutoff = InternalCommandTestHarness.Epoch.AddHours(-1);
        var (signer, settings) = Signing(enforceAfter: cutoff);
        var row = Add(Context(signer: null), Admin42, InternalCommandTestHarness.EpochUtc.AddMinutes(30));
        var context = Context(signer);

        await Processor(context, signer, settings).ProcessDueCommandsAsync(TestContext.Current.CancellationToken);

        OriginClaims.Parse((await ReloadAsync(context, row.Id)).UserPermissions).Signature
            .Should().BeNull("once enforcing, an unsigned row is never vouched for");
    }

    private (OriginSigner Signer, OriginSigningSettings Settings) Signing(
        OriginSigningMode mode = OriginSigningMode.Enforce,
        DateTimeOffset? enforceAfter = null)
    {
        var settings = OriginSignerTests.Settings(mode, enforceAfter: enforceAfter);
        return (new OriginSigner(Options.Create(settings), _clock, new RecordingLogger<OriginSigner>()), settings);
    }

    private InternalCommandTestHarness.InternalCommandTestContext Context(OriginSigner? signer)
    {
        var context = InternalCommandTestHarness.InternalCommandTestContext.Create(_connection, signer);
        _disposables.Add(context);
        return context;
    }

    private static InternalCommandMessage Add(
        InternalCommandTestHarness.InternalCommandTestContext context,
        InternalCommandOrigin origin,
        DateTime? scheduledOn = null)
    {
        var row = InternalCommandMessage.FromCommand(
            new RecordingCommand("payload"),
            scheduledOn ?? InternalCommandTestHarness.EpochUtc,
            InternalCommandTestHarness.EpochUtc,
            origin);
        context.Add(row);
        context.SaveChanges();
        context.ChangeTracker.Clear();
        return row;
    }

    private static Task<InternalCommandMessage> ReloadAsync(InternalCommandTestHarness.InternalCommandTestContext context, Guid id)
    {
        context.ChangeTracker.Clear();
        return context.Set<InternalCommandMessage>().AsNoTracking()
            .SingleAsync(c => c.Id == id, TestContext.Current.CancellationToken);
    }

    private InternalCommandProcessor Processor(
        InternalCommandTestHarness.InternalCommandTestContext context,
        OriginSigner signer,
        OriginSigningSettings settings)
    {
        (InternalCommandProcessor processor, ServiceProvider services) = InternalCommandTestHarness.CreateProcessor(
            context,
            InternalCommandTestHarness.Settings(),
            _clock,
            collection =>
            {
                InternalCommandTestHarness.AddRecordingCommandPipeline(collection, _log);
                collection.AddSingleton(signer);
                collection.AddSingleton(Options.Create(settings));
            });

        _disposables.Add(services);
        return processor;
    }
}
