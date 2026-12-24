using System.Data.Common;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

/// <content>Rolls transactions back: on a business failure, and best-effort after an error.</content>
internal sealed partial class TransactionRunner
{
    /// <summary>
    /// Rolls back every open transaction after the operation returned a failure, and forgets what was
    /// owed to it: the aggregate changes and their outbox rows are gone, so a deferred event dispatch
    /// must never run, nor survive into a retry of the same operation.
    /// </summary>
    private void RollbackTransaction()
    {
        contexts.TransactionActive = false;
        foreach (var context in contexts.Snapshot().Where(ScopedContextSet.SupportsTransactions).Where(ScopedContextSet.HasActiveTransaction).ToArray())
            context.Database.RollbackTransaction();

        foreach (var context in contexts.Snapshot())
            DropDeferredWork(context);
    }

    /// <summary>
    /// Best-effort cleanup when an error is already on its way to the caller: the operation threw, or a
    /// commit failed (commits are sequential, so later sources may still be open). Each context is
    /// handled on its own, and a rollback that fails is logged, never thrown: it must not replace the
    /// error being reported, and it must not leave another source's transaction open, or the next
    /// attempt would commit this attempt's writes together with its own. After an ambiguous commit the
    /// outbox rows are the only delivery record left, and the outbox processor delivers them if the
    /// commit did land.
    /// </summary>
    private void AbandonOpenTransactions()
    {
        contexts.TransactionActive = false;

        foreach (var (source, context) in contexts.SnapshotEntries())
        {
            DropDeferredWork(context);

            if (ScopedContextSet.SupportsTransactions(context) && ScopedContextSet.HasActiveTransaction(context))
                AbandonTransaction(source, context);
        }
    }

    private static void AbandonTransaction(DataSourceKey source, ApplicationDbContext context)
    {
        try
        {
            context.Database.RollbackTransaction();
        }
#pragma warning disable CA1031 // The connection may be gone or the transaction already ended by the error being reported, which stays the reported one
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRollbackFailed(context.CreateLogger<DbContextFactory>(), source.ToString(), ex);
            CloseTransaction(source, context);
        }
    }

    /// <summary>
    /// Closes a transaction whose rollback failed. EF keeps it as the current one, so the next attempt
    /// would run inside it instead of beginning its own.
    /// </summary>
    private static void CloseTransaction(DataSourceKey source, ApplicationDbContext context)
    {
        try
        {
            context.Database.CurrentTransaction?.Dispose();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            LogTransactionCloseFailed(context.CreateLogger<DbContextFactory>(), source.ToString(), ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rolling back the transaction on {DataSourceName} failed; the error that caused the rollback is reported separately")]
    private static partial void LogRollbackFailed(ILogger logger, string dataSourceName, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the transaction on {DataSourceName} failed after its rollback failed; it ends when its connection does")]
    private static partial void LogTransactionCloseFailed(ILogger logger, string dataSourceName, Exception exception);
}
