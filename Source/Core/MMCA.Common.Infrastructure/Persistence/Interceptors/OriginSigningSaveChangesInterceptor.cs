using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.Outbox;

namespace MMCA.Common.Infrastructure.Persistence.Interceptors;

/// <summary>
/// Signs the origin of every outbox and internal-command row a save adds (STRIDE-S-001/T-001), so the
/// processor that later restores the row's user, roles, permissions and tenant can tell a row this
/// application wrote from one written straight into the table.
/// </summary>
/// <remarks>
/// <para>
/// One interceptor rather than a call at each writer: the domain-event capture, both event buses, the
/// internal-command scheduler and any row a host adds itself all pass through a save, and it is
/// registered after the domain-event interceptor so the rows that one adds are signed too.
/// </para>
/// <para>
/// The signature rides in the row's <c>UserPermissions</c> value as a <c>sig</c> member (see
/// <see cref="OriginClaims.WithSignature"/>), so no consumer needs a migration. A row that already
/// carries one is left alone.
/// </para>
/// </remarks>
/// <param name="signer">The host's origin signer.</param>
internal sealed class OriginSigningSaveChangesInterceptor(OriginSigner signer) : SaveChangesInterceptor
{
    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        SignAddedRows(eventData?.Context);
        return base.SavingChanges(eventData!, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        SignAddedRows(eventData?.Context);
        return base.SavingChangesAsync(eventData!, result, cancellationToken);
    }

    private void SignAddedRows(DbContext? context)
    {
        if (context is null || !signer.IsActive)
        {
            return;
        }

        foreach (var entry in context.ChangeTracker.Entries<OutboxMessage>())
        {
            if (entry.State != EntityState.Added)
            {
                continue;
            }

            var row = entry.Entity;
            Stamp(entry, row.UserPermissions, OriginEnvelope.ForRow(
                OriginHop.Outbox, row.Id, row.EventType, row.Payload, row.UserId, row.UserRoles, row.UserPermissions, row.TenantId, row.CorrelationId));
        }

        foreach (var entry in context.ChangeTracker.Entries<InternalCommandMessage>())
        {
            if (entry.State != EntityState.Added)
            {
                continue;
            }

            var row = entry.Entity;
            Stamp(entry, row.UserPermissions, OriginEnvelope.ForRow(
                OriginHop.InternalCommand, row.Id, row.CommandType, row.Payload, row.UserId, row.UserRoles, row.UserPermissions, row.TenantId, row.CorrelationId));
        }
    }

    private void Stamp<TRow>(
        Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<TRow> entry,
        string? userPermissions,
        in OriginEnvelope envelope)
        where TRow : class
    {
        if (OriginClaims.Parse(userPermissions).Signature is not null
            || signer.Sign(envelope) is not { } signature)
        {
            return;
        }

        // Through the entry, not the CLR property: UserPermissions is init-only, and EF writes it the
        // way it materializes a row.
        entry.Property(nameof(OutboxMessage.UserPermissions)).CurrentValue = OriginClaims.WithSignature(userPermissions, signature);
    }
}
