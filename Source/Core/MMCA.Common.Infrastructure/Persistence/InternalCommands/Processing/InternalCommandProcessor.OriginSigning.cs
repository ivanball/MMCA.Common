using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <content>The origin signing rollout step of the processor (STRIDE-S-001/T-001).</content>
public sealed partial class InternalCommandProcessor
{
    private bool _legacyRowsSigned;

    /// <summary>
    /// Origin signing rollout (STRIDE-S-001/T-001): signs, once per process start and only while an
    /// enforcing configuration is still inside its grace window, the pending unsigned rows due at or
    /// after the cutoff. Rows written by the previous version carry no signature and would otherwise
    /// run with no user once enforcement starts; rows due before the cutoff drain unsigned inside the
    /// window anyway. The window trusts unsigned rows by design, so this extends that trust only to rows
    /// already queued during it, and never runs after the cutoff.
    /// </summary>
    private async Task SignLegacyRowsOnceAsync(CancellationToken cancellationToken)
    {
        if (_legacyRowsSigned)
        {
            return;
        }

        _legacyRowsSigned = true;

        using var probe = scopeFactory.CreateScope();
        if (probe.ServiceProvider.GetService<OriginSigner>() is not { IsGraceOpen: true } signer
            || probe.ServiceProvider.GetService<IOptions<OriginSigningSettings>>()?.Value.EnforceAfterUtc is not { } cutoff)
        {
            return;
        }

        foreach (var target in GetTargets())
        {
            var sourceName = target.ToString();
            try
            {
                var signed = await SignLegacyRowsAsync(target, signer, cutoff.UtcDateTime, cancellationToken).ConfigureAwait(false);
                if (signed > 0)
                {
                    LogLegacyRowsSigned(logger, signed, sourceName);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogSourceError(logger, sourceName, ex);
            }
        }
    }

    private async Task<int> SignLegacyRowsAsync(
        TenantDataSourceTarget target,
        OriginSigner signer,
        DateTime dueFrom,
        CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateTenantScope(target);
        var context = scope.ServiceProvider.GetRequiredService<IDbContextFactory>().GetDbContext(target.Source);
        var rows = await context.Set<InternalCommandMessage>()
            .Where(c => c.ProcessedOn == null && c.DeadLetteredOn == null && c.ScheduledOn >= dueFrom)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var signed = 0;
        foreach (var row in rows)
        {
            if (SignatureFor(signer, row) is not { } signature)
            {
                continue;
            }

            context.Entry(row).Property(nameof(InternalCommandMessage.UserPermissions)).CurrentValue =
                Context.OriginClaims.WithSignature(row.UserPermissions, signature);
            signed++;
        }

        if (signed > 0)
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return signed;
    }

    private static string? SignatureFor(OriginSigner signer, InternalCommandMessage row) =>
        Context.OriginClaims.Parse(row.UserPermissions).Signature is null
            ? signer.Sign(OriginEnvelope.ForRow(
                OriginHop.InternalCommand, row.Id, row.CommandType, row.Payload, row.UserId, row.UserRoles, row.UserPermissions, row.TenantId, row.CorrelationId))
            : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "Signed the origin of {Count} pending internal command(s) written before origin signing on {DataSource}, inside the enforcement grace window.")]
    private static partial void LogLegacyRowsSigned(ILogger logger, int count, string dataSource);
}
