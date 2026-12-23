using System.Data.Common;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;
using StoreUnderTest = MMCA.Common.Infrastructure.Persistence.Auth.EFRefreshSessionStore;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Auth;

/// <summary>
/// The sign-out side of the rotation race that SQLite cannot produce by itself: on a server database
/// the UPDATE can wait on the row a renewal holds and come back having changed nothing, because the
/// successor row was inserted after the statement started. The interceptor stands in for that.
/// </summary>
public sealed class EFRefreshSessionStoreRevokeSignInTests
{
    private static readonly DateTime Now = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task RevokeSignInAsync_WhenTheFirstWriteMissesTheSuccessorOfARenewal_WritesAgain()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        RefreshSession listed = RefreshSession.Create(42, "phone-0", Now.AddHours(-1), Now.AddDays(7)).Value!;
        RefreshSession renewed = listed.CreateSuccessor("phone-1", Now, Now.AddDays(7)).Value!;
        listed.Revoke(Now, RefreshSession.ReasonRotated, renewed.TokenHash);
        var missed = new MissTheFirstUpdate();
        await using ApplicationDbContext context =
            RefreshSessionCleanupServiceTests.SessionCleanupTestContext.Create(connection, missed);
        context.AddRange(listed, renewed);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        context.ChangeTracker.Clear();
        missed.Armed = true;

        var revoked = await NewStore(context).RevokeSignInAsync(listed, Now, TestContext.Current.CancellationToken);

        revoked.Should().BeTrue();
        missed.Armed.Should().BeFalse("the first write was the one that missed");
        RefreshSession[] rows = await context.Set<RefreshSession>().AsNoTracking().ToArrayAsync(TestContext.Current.CancellationToken);
        rows.Single(r => r.Id == renewed.Id).ReasonRevoked.Should().Be(RefreshSession.ReasonSignedOut);
        rows.Single(r => r.Id == listed.Id).ReasonRevoked.Should().Be(RefreshSession.ReasonRotated);
    }

    private static StoreUnderTest NewStore(ApplicationDbContext context)
    {
        var dbContextFactory = new Mock<IDbContextFactory>();
        dbContextFactory.Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>())).Returns(context);
        return new StoreUnderTest(
            dbContextFactory.Object,
            new EmptyEntityDataSourceRegistry(),
            Mock.Of<IDataSourceResolver>(),
            Options.Create(new RefreshSessionSettings { Enabled = true }));
    }

    /// <summary>Answers the first UPDATE sent while armed with "no row affected", without running it.</summary>
    private sealed class MissTheFirstUpdate : DbCommandInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Armed)
            {
                return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
            }

            Armed = false;
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
        }
    }
}
