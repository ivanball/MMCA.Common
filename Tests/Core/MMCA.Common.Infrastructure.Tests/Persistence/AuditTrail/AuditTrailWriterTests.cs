using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Tests.Scheduling;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.AuditTrail;

/// <summary>
/// Coverage for <see cref="AuditTrailWriter"/>: the identifying-columns-only row it saves, the row with
/// one named note, and the no-op both are in a host whose trail is off or whose model has no trail
/// table (which the member with a note reports to its caller).
/// </summary>
public sealed class AuditTrailWriterTests : IDisposable
{
    private const string EntityType = "MMCA.Tests.User";

    private readonly FakeTimeProvider _timeProvider = AuditTrailTestHarness.CreateTimeProvider();
    private readonly AuditTrailTestContext _context;
    private readonly Mock<IDbContextFactory> _dbContextFactory = new();

    public AuditTrailWriterTests() => _context = AuditTrailTestContext.Create(_timeProvider);

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task RecordAsync_WhenEnabled_SavesOneSummaryRowWithIdentifiersOnly()
    {
        await CreateWriter().RecordAsync(EntityType, "7", "Exported", actorId: 9);

        var row = (await _context.TrailRows.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        row.EntityType.Should().Be(EntityType);
        row.EntityKey.Should().Be("7");
        row.Operation.Should().Be("Exported");
        row.ChangedBy.Should().Be(9);
        row.ChangedOn.Should().Be(AuditTrailTestHarness.EpochUtc);
        row.PropertyName.Should().BeNull("an event row names no property");
        row.OldValue.Should().BeNull("an event row carries no value, so it can never copy the data it describes");
        row.NewValue.Should().BeNull();
    }

    [Fact]
    public async Task RecordAsync_TheRowIsWhatTheReaderReturnsForThatEntity()
    {
        await CreateWriter().RecordAsync(EntityType, "7", "Exported", actorId: 9);

        var reader = new AuditTrailReader(_dbContextFactory.Object, CreateResolver(), EnabledSettings());
        var history = await reader.GetForEntityAsync(EntityType, "7");

        history.Should().ContainSingle().Which.Operation.Should().Be("Exported");
    }

    [Fact]
    public async Task RecordAsync_WhenDisabled_ResolvesNoContextAndWritesNothing()
    {
        var writer = CreateWriter(Options.Create(new AuditTrailSettings { Enabled = false }));

        await writer.RecordAsync(EntityType, "7", "Exported", actorId: 9);

        _dbContextFactory.Verify(f => f.GetDbContext(It.IsAny<DataSourceKey>()), Times.Never);
        (await _context.TrailRows.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RecordAsync_WhenTheSourceHasNoTrailTable_WritesNothing()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var trailless = SchedulerTestHarness.SchedulerTestContext.Create(connection);

        Func<Task> act = () => CreateWriter(context: trailless).RecordAsync(EntityType, "7", "Exported", actorId: 9);

        await act.Should().NotThrowAsync("the writer is registered before the trail is switched on");
    }

    [Fact]
    public async Task RecordAsync_OperationWiderThanTheColumn_Throws()
    {
        Func<Task> act = () => CreateWriter().RecordAsync(EntityType, "7", new string('x', 17), actorId: 9);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await _context.TrailRows.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RecordWithNoteAsync_WhenEnabled_SavesTheNoteUnderItsName_AndSaysSo()
    {
        var recorded = await CreateWriter().RecordWithNoteAsync(
            EntityType, "7", "Exported", actorId: 9, noteName: "IdentityCheck", note: "Passport shown on a video call");

        recorded.Should().BeTrue();
        var row = (await _context.TrailRows.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        row.EntityType.Should().Be(EntityType);
        row.EntityKey.Should().Be("7");
        row.Operation.Should().Be("Exported");
        row.ChangedBy.Should().Be(9);
        row.ChangedOn.Should().Be(AuditTrailTestHarness.EpochUtc);
        row.PropertyName.Should().Be("IdentityCheck");
        row.OldValue.Should().BeNull();
        row.NewValue.Should().Be("Passport shown on a video call");
    }

    // The staff removal of a second factor writes up to 500 characters under a 16 character operation.
    [Fact]
    public async Task RecordWithNoteAsync_KeepsANoteOfFiveHundredCharactersWhole()
    {
        var note = new string('n', 499) + "z";

        (await CreateWriter().RecordWithNoteAsync(EntityType, "7", "TwoFactorRemoved", actorId: 9, "IdentityCheck", note)).Should().BeTrue();

        var row = (await _context.TrailRows.AsNoTracking().ToListAsync()).Should().ContainSingle().Subject;
        row.Operation.Should().Be("TwoFactorRemoved");
        row.NewValue.Should().Be(note);
    }

    [Fact]
    public async Task RecordWithNoteAsync_WhenDisabled_ResolvesNoContext_AndSaysNothingWasRecorded()
    {
        var writer = CreateWriter(Options.Create(new AuditTrailSettings { Enabled = false }));

        var recorded = await writer.RecordWithNoteAsync(EntityType, "7", "Exported", actorId: 9, "IdentityCheck", "note");

        recorded.Should().BeFalse();
        _dbContextFactory.Verify(f => f.GetDbContext(It.IsAny<DataSourceKey>()), Times.Never);
        (await _context.TrailRows.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RecordWithNoteAsync_WhenTheSourceHasNoTrailTable_SaysNothingWasRecorded()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var trailless = SchedulerTestHarness.SchedulerTestContext.Create(connection);

        var recorded = await CreateWriter(context: trailless).RecordWithNoteAsync(
            EntityType, "7", "Exported", actorId: 9, "IdentityCheck", "note");

        recorded.Should().BeFalse();
    }

    [Fact]
    public async Task RecordWithNoteAsync_InsideATransactionThatIsRolledBack_LeavesNoRow()
    {
        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            (await CreateWriter().RecordWithNoteAsync(EntityType, "7", "Exported", actorId: 9, "IdentityCheck", "note")).Should().BeTrue();
            await transaction.RollbackAsync();
        }

        (await _context.TrailRows.CountAsync()).Should().Be(0);
    }

    private AuditTrailWriter CreateWriter(IOptions<AuditTrailSettings>? options = null, ApplicationDbContext? context = null)
    {
        _dbContextFactory
            .Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>()))
            .Returns(context ?? _context);

        return new AuditTrailWriter(_dbContextFactory.Object, CreateResolver(), options ?? EnabledSettings(), _timeProvider);
    }

    private static IOptions<AuditTrailSettings> EnabledSettings() =>
        Options.Create(new AuditTrailSettings { Enabled = true, DataSource = DataSource.Sqlite });

    private static IDataSourceResolver CreateResolver()
    {
        var resolver = new Mock<IDataSourceResolver>();
        resolver
            .Setup(r => r.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()))
            .Returns((DataSource engine, string _) => DataSourceKey.Default(engine));
        return resolver.Object;
    }
}
