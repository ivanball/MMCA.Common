using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Auth.Administration;

/// <summary>
/// Runs one edit of a role's stored grants exclusively and atomically: under a per-role
/// <see cref="IDistributedLock"/> (exclusive across replicas when the host has Redis), inside one
/// <see cref="IDbContextFactory.ExecuteInTransactionAsync{TResult}"/> unit, so two administrators
/// editing the same role cannot each diff against the rows before the other's writes, and a refusal
/// or failure part-way through leaves no row written.
/// </summary>
/// <remarks>
/// Called from inside an already open transaction, the unit joins it, and the outer scope's commit is
/// then what makes the edit durable. The lock is released when the unit returns, so in that case the
/// outer scope's remaining work runs unguarded; the shipped controller calls the service directly.
/// </remarks>
/// <param name="dbContextFactory">Runs the edit as one transactional unit.</param>
/// <param name="distributedLock">Serializes the edits of one role across requests and replicas.</param>
internal sealed class PermissionRoleEditUnit(IDbContextFactory dbContextFactory, IDistributedLock distributedLock)
{
    /// <summary>The error code an edit answers when another edit of the same role holds the lock.</summary>
    internal const string RoleBusyCode = "PermissionGrant.RoleBusy";

    // Comfortably above an edit's read and handful of writes: the crash guard, not the expected hold.
    private static readonly TimeSpan LockTimeToLive = TimeSpan.FromSeconds(30);

    // How long a second administrator waits behind the first before being told to retry.
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs <paramref name="edit"/> under <paramref name="canonicalRole"/>'s lock, inside one
    /// transaction that a failure result or a throw rolls back.
    /// </summary>
    /// <typeparam name="TValue">The edit's success value.</typeparam>
    /// <param name="canonicalRole">The role's canonical spelling; the lock key folds its case.</param>
    /// <param name="requestedRole">The role as the caller named it, for the busy error's target.</param>
    /// <param name="edit">The read and the writes of the edit.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The edit's result, or a <see cref="RoleBusyCode"/> conflict when the lock stayed taken.</returns>
    public async Task<Result<TValue>> RunAsync<TValue>(
        string canonicalRole,
        string requestedRole,
        Func<CancellationToken, Task<Result<TValue>>> edit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(edit);

        var handle = await distributedLock
            .TryAcquireAsync(LockKey(canonicalRole), LockTimeToLive, LockWait, cancellationToken)
            .ConfigureAwait(false);
        if (handle is null)
        {
            return Result.Failure<TValue>(Error.Conflict(
                RoleBusyCode,
                "Another change to this role's permissions is in progress. Try again.",
                nameof(IRoleAdministrationService),
                requestedRole));
        }

        await using (handle.ConfigureAwait(false))
        {
            return await dbContextFactory.ExecuteInTransactionAsync(edit, cancellationToken).ConfigureAwait(false);
        }
    }

    // Case-folded so two spellings of one role contend for one lock.
    private static string LockKey(string canonicalRole) =>
        "lock:permission-grants:role:" + canonicalRole.ToUpperInvariant();
}
