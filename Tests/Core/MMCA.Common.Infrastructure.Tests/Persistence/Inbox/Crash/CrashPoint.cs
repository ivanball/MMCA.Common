using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Inbox.Crash;

/// <summary>What the process was doing when it died.</summary>
public enum CrashMoment
{
    /// <summary>A context was about to save, outside any transaction.</summary>
    Save,

    /// <summary>A context was about to commit the handler's transaction.</summary>
    Commit,
}

/// <summary>
/// Kills a process between two of its database writes. When the given number of different contexts has
/// reached the moment, the committed state of every database is copied away and the write never
/// returns: no catch block, finally block or later statement of that process runs before the test has
/// read the copy. An exception would not do, because the handler base cleans up after one.
/// </summary>
/// <param name="moment">The write to die in.</param>
/// <param name="contextNumber">Die when this many different contexts have reached it (2 is "between the first and the second").</param>
/// <param name="takeImage">Copies the databases as they are at that instant.</param>
internal sealed class CrashPoint(CrashMoment moment, int contextNumber, Action takeImage)
    : DbTransactionInterceptor, ISaveChangesInterceptor
{
    private readonly HashSet<DbContext> _contexts = [];
    private readonly TaskCompletionSource _died = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets a task that completes once the process is dead and its databases are copied.</summary>
    public Task Died => _died.Task;

    /// <summary>Lets the dead process unwind, for the test's own cleanup only.</summary>
    public void Release() => _released.TrySetException(new InvalidOperationException("The crashed process was released by the test."));

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (IsReached(CrashMoment.Save, eventData.Context))
            Block();

        return result;
    }

    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (IsReached(CrashMoment.Save, eventData.Context))
            await _released.Task;

        return result;
    }

    public override InterceptionResult TransactionCommitting(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result)
    {
        if (IsReached(CrashMoment.Commit, eventData.Context))
            Block();

        return result;
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (IsReached(CrashMoment.Commit, eventData.Context))
            await _released.Task;

        return result;
    }

    private bool IsReached(CrashMoment current, DbContext? context)
    {
        if (current != moment || context is null || _died.Task.IsCompleted || !_contexts.Add(context) || _contexts.Count != contextNumber)
            return false;

        takeImage();
        _died.SetResult();
        return true;
    }

    // A synchronous write can only be stopped by stopping its thread.
#pragma warning disable VSTHRD002
    private void Block() => _released.Task.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
}
