using System.Globalization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;

namespace MMCA.Common.Infrastructure.Tests.Persistence.AuditTrail;

/// <summary>
/// PER-101 and PER-102: the change trail's store-generated-key fix-up. A save with no transaction of
/// its own that inserts an audited identity-keyed row runs inside a transaction opened INSIDE the
/// execution strategy, so the data, the trail row and its rewritten key commit together or not at
/// all; and the rewrite is one set-based statement per batch rather than one per row.
/// </summary>
public sealed class AuditTrailKeyFixUpTests : IDisposable
{
    private readonly FakeTimeProvider _timeProvider = AuditTrailTestHarness.CreateTimeProvider();
    private readonly List<AuditTrailTestContext> _contexts = [];

    public void Dispose()
    {
        foreach (var context in _contexts)
        {
            context.Dispose();
        }
    }

    // ── PER-101: atomicity ──
    [Fact]
    public async Task Save_WithNoTransaction_RunsTheFixUpInsideOne_AndLeavesNoneOpen()
    {
        var context = Create();
        var thing = new AuditedThing { Name = "Keyed" };
        context.AuditedThings.Add(thing);

        await context.SaveChangesAsync(userId: 1, Ct);

        context.TransactionOpenAtSavedChanges.Should().BeTrue("the fix-up must commit with the insert it describes");
        context.Database.CurrentTransaction.Should().BeNull("the save owns the transaction it opened");
        (await SingleRowAsync(context)).EntityKey.Should().Be(Key(thing));
        context.Entry(thing).State.Should().Be(EntityState.Unchanged, "acceptance follows the commit");
    }

    [Fact]
    public async Task Save_WithNoPendingGeneratedKey_OpensNoExtraTransaction()
    {
        var context = Create();
        context.AuditedAggregateThings.Add(new AuditedAggregateThing { Id = 11, Name = "Explicit key" });

        await context.SaveChangesAsync(userId: 1, Ct);

        context.TransactionOpenAtSavedChanges.Should().BeFalse("an application-assigned key needs no fix-up, so EF's own transaction suffices");
        (await SingleRowAsync(context)).EntityKey.Should().Be("11");
    }

    [Fact]
    public async Task Save_FailingAfterTheInsert_RollsBackDataAndTrail_AndALaterSaveWritesEachOnce()
    {
        var context = Create();
        var thing = new AuditedThing { Name = "Doomed once" };
        context.AuditedThings.Add(thing);
        context.FailOnceAfterInsert = true;

        var failed = async () => await context.SaveChangesAsync(userId: 1, Ct);
        await failed.Should().ThrowAsync<DbUpdateException>();

        (await context.AuditedThings.AsNoTracking().CountAsync(Ct)).Should().Be(0, "the insert rolled back with the fix-up");
        (await context.TrailRows.AsNoTracking().CountAsync(Ct)).Should().Be(0, "a committed trail row with a temporary key is what PER-101 removes");

        await context.SaveChangesAsync(userId: 1, Ct);

        (await context.AuditedThings.AsNoTracking().CountAsync(Ct)).Should().Be(1);
        var row = await SingleRowAsync(context);
        row.EntityKey.Should().Be(Key(thing), "the abandoned attempt's staged row is discarded, not written twice");
    }

    [Fact]
    public void SyncSave_FailingAfterTheInsert_RollsBackDataAndTrail()
    {
        var context = Create();
        context.AuditedThings.Add(new AuditedThing { Name = "Doomed sync" });
        context.FailOnceAfterInsert = true;

        var failed = () => context.SaveChanges(userId: 1);
        failed.Should().Throw<DbUpdateException>();

        context.AuditedThings.AsNoTracking().Count().Should().Be(0);
        context.TrailRows.AsNoTracking().Count().Should().Be(0);
    }

    [Fact]
    public async Task Save_UnderARetryingStrategy_RetriesATransientFaultAfterTheInsert_AndWritesOnce()
    {
        var context = Create(retrying: true);
        var thing = new AuditedThing { Name = "Retried" };
        context.AuditedThings.Add(thing);
        context.FailOnceAfterInsert = true;

        await context.SaveChangesAsync(userId: 1, Ct);

        (await context.AuditedThings.AsNoTracking().CountAsync(Ct)).Should().Be(1, "the strategy re-ran the rolled-back attempt once");
        (await SingleRowAsync(context)).EntityKey.Should().Be(Key(thing));
    }

    // -- F15: a failure past the insert re-arms the discard for the capture's own rows only --
    [Fact]
    public async Task Save_FailingAfterTheInsert_ALaterSaveKeepsATrailRowAnotherWriterAdded()
    {
        var context = Create();
        var foreign = AuditTrailSaveChangesInterceptorTests.ForeignRow();
        context.TrailRows.Add(foreign);
        var thing = new AuditedThing { Name = "Doomed once, with company" };
        context.AuditedThings.Add(thing);
        context.FailOnceAfterInsert = true;

        var failed = async () => await context.SaveChangesAsync(userId: 1, Ct);
        await failed.Should().ThrowAsync<DbUpdateException>();

        await context.SaveChangesAsync(userId: 1, Ct);

        var rows = await context.TrailRows.AsNoTracking().ToListAsync(Ct);
        rows.Should().HaveCount(2, "the writer's row and the capture's row are each written once");
        rows.Should().ContainSingle(r => r.Id == foreign.Id);
        rows.Should().ContainSingle(r => r.Operation == "Added").Which.EntityKey.Should().Be(Key(thing));
    }

    [Fact]
    public async Task Save_UnderARetryingStrategy_KeepsATrailRowAnotherWriterAdded()
    {
        var context = Create(retrying: true);
        var foreign = AuditTrailSaveChangesInterceptorTests.ForeignRow();
        context.TrailRows.Add(foreign);
        context.AuditedThings.Add(new AuditedThing { Name = "Retried, with company" });
        context.FailOnceAfterInsert = true;

        await context.SaveChangesAsync(userId: 1, Ct);

        var rows = await context.TrailRows.AsNoTracking().ToListAsync(Ct);
        rows.Should().HaveCount(2, "the strategy's re-run must not drop a row the capture did not stage");
        rows.Should().ContainSingle(r => r.Id == foreign.Id);
    }

    [Fact]
    public async Task Save_InsideTheCallersTransaction_JoinsIt()
    {
        var context = Create();
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        context.AuditedThings.Add(new AuditedThing { Name = "Joined" });

        await context.SaveChangesAsync(userId: 1, Ct);

        context.Database.CurrentTransaction.Should().BeSameAs(transaction, "the save never opens or ends a transaction it does not own");
        await transaction.RollbackAsync(Ct);
        (await context.TrailRows.AsNoTracking().CountAsync(Ct)).Should().Be(0);
    }

    // ── PER-102: set-based ──
    [Fact]
    public async Task Save_OfSeveralIdentityKeyedRows_RewritesEveryKeyInOneStatement()
    {
        var context = Create();
        var things = Enumerable.Range(1, 5).Select(i => new AuditedThing { Name = "Bulk " + i.ToString(CultureInfo.InvariantCulture) }).ToArray();
        context.AuditedThings.AddRange(things);
        context.Commands.Clear();

        await context.SaveChangesAsync(userId: 1, Ct);

        var fixUps = FixUpStatements(context);
        fixUps.Should().ContainSingle("one set-based statement replaces one round trip per row");
        CountOccurrences(fixUps[0], "CASE").Should().Be(1, "EF flattens the nested conditional into one CASE, so no engine nesting limit applies");

        var rows = await context.TrailRows.AsNoTracking().ToListAsync(Ct);
        rows.Select(r => r.EntityKey).Should().BeEquivalentTo(things.Select(Key));
    }

    [Fact]
    public async Task Save_OfMoreRowsThanOneBatch_SplitsTheRewriteIntoBatches()
    {
        var context = Create();
        var count = AuditTrailSaveChangesInterceptor.KeyFixUpBatchSize + 3;
        var things = Enumerable.Range(1, count).Select(i => new AuditedThing { Name = "Big " + i.ToString(CultureInfo.InvariantCulture) }).ToArray();
        context.AuditedThings.AddRange(things);
        context.Commands.Clear();

        await context.SaveChangesAsync(userId: 1, Ct);

        FixUpStatements(context).Should().HaveCount(2);
        var rows = await context.TrailRows.AsNoTracking().ToListAsync(Ct);
        rows.Select(r => r.EntityKey).Should().BeEquivalentTo(things.Select(Key));
    }

    [Fact]
    public async Task Save_AfterTheFixUp_LeavesTheTrailRowsClean_SoALaterSaveIssuesNoUpdate()
    {
        var context = Create();
        context.AuditedThings.AddRange(new AuditedThing { Name = "A" }, new AuditedThing { Name = "B" });
        await context.SaveChangesAsync(userId: 1, Ct);
        context.Commands.Clear();

        await context.SaveChangesAsync(userId: 1, Ct);

        context.Commands.Should().BeEmpty("the tracked trail rows already carry the rewritten key");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Key(AuditedThing thing) => thing.Id.ToString(CultureInfo.InvariantCulture);

    private static List<string> FixUpStatements(AuditTrailTestContext context) =>
        [.. context.Commands.Where(IsTrailUpdate)];

    private static bool IsTrailUpdate(string command) =>
        command.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
        && command.Contains("AuditTrailEntries", StringComparison.Ordinal);

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        for (var index = text.IndexOf(token, StringComparison.Ordinal); index >= 0; index = text.IndexOf(token, index + token.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static Task<AuditTrailEntry> SingleRowAsync(AuditTrailTestContext context) =>
        context.TrailRows.AsNoTracking().SingleAsync(Ct);

    private AuditTrailTestContext Create(bool retrying = false)
    {
        var context = AuditTrailTestContext.Create(_timeProvider, retrying: retrying);
        _contexts.Add(context);
        return context;
    }
}
