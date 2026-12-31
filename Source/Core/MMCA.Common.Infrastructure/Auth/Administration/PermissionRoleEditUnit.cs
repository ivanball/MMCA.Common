using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Domain.Auth;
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
/// <para>
/// A removed grant takes its own <c>GrantedAt</c> and <c>GrantedBy</c> with it, so the unit also records
/// each removal (<see cref="RecordRemovalAsync"/>): who took which permission from which role, and when.
/// </para>
/// </remarks>
/// <param name="dbContextFactory">Runs the edit as one transactional unit.</param>
/// <param name="distributedLock">Serializes the edits of one role across requests and replicas.</param>
/// <param name="auditTrail">Keeps the removals, when the host has the audit trail on.</param>
/// <param name="currentUser">Names who removed the grant.</param>
/// <param name="logger">Logs every removal, whether or not the trail keeps it.</param>
internal sealed partial class PermissionRoleEditUnit(
    IDbContextFactory dbContextFactory,
    IDistributedLock distributedLock,
    IAuditTrailWriter auditTrail,
    ICurrentUserService currentUser,
    ILogger<PermissionRoleEditUnit> logger)
{
    /// <summary>The error code an edit answers when another edit of the same role holds the lock.</summary>
    internal const string RoleBusyCode = "PermissionGrant.RoleBusy";

    /// <summary>The trail operation of a removal, the word the trail uses for any deleted row.</summary>
    internal const string RemovalOperation = "Deleted";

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

    /// <summary>
    /// Records that a stored grant was removed, on the change-history trail of
    /// <see cref="PermissionGrant"/> under the role's name. Called inside the edit, so the record commits
    /// or rolls back with the removal. A host without the trail keeps the log line alone.
    /// </summary>
    /// <param name="canonicalRole">The role the permission was taken from.</param>
    /// <param name="permission">The removed permission.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the removal is recorded.</returns>
    public async Task RecordRemovalAsync(string canonicalRole, string permission, CancellationToken cancellationToken)
    {
        await auditTrail
            .RecordWithNoteAsync(
                typeof(PermissionGrant).FullName!,
                canonicalRole,
                RemovalOperation,
                currentUser.UserId,
                nameof(PermissionGrant.Permission),
                permission,
                cancellationToken)
            .ConfigureAwait(false);

        LogPermissionRemoved(logger, permission, canonicalRole, currentUser.UserId);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stored permission {Permission} is being removed from role {Role} by user {UserId}.")]
    private static partial void LogPermissionRemoved(ILogger logger, string permission, string role, UserIdentifierType? userId);

    // Case-folded so two spellings of one role contend for one lock.
    private static string LockKey(string canonicalRole) =>
        "lock:permission-grants:role:" + canonicalRole.ToUpperInvariant();
}
