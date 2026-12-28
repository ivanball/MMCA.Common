using System.Diagnostics;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

namespace MMCA.Common.Infrastructure.Persistence.AuditTrail;

/// <summary>
/// Writes explicit, non-change events to the <c>AuditTrailEntries</c> table: one row per call, in
/// the database <see cref="AuditTrailReader"/> reads for the same entity type (the shared rule is
/// <see cref="AuditTrailSource"/>), so the event shows in the entity's history.
/// </summary>
/// <remarks>
/// <para>
/// <b>Inert until the trail is on.</b> With <c>AuditTrail:Enabled</c> false (the default, and the
/// value an unbound section yields in a host that never called <c>AddAuditTrail</c>) it returns
/// without resolving a context. With the flag on but no trail table in the target model (Cosmos, or
/// no model contributor) it records nothing either, the same model check the interceptor and the
/// reader make.
/// </para>
/// <para>
/// The row is shaped like the interceptor's summary rows (no property name, no values; with a note, its
/// name and the note as the new value) and stamped
/// the same way: the UTC time from <see cref="TimeProvider"/>, the ambient trace id, and the
/// context's current tenant. It is saved as the actor's save, like
/// <c>InternalCommandScheduler</c>'s, because the context is the scope's shared one and anything
/// else pending on it is flushed by the same save. Inside an open transaction the row commits or
/// rolls back with it.
/// </para>
/// </remarks>
/// <param name="dbContextFactory">Scoped factory resolving the context for the trail's data source.</param>
/// <param name="dataSourceResolver">Resolver mapping the configured engine to its physical Default source.</param>
/// <param name="options">Bound audit-trail settings.</param>
/// <param name="timeProvider">Provides the UTC capture timestamp.</param>
/// <param name="entityDataSources">
/// Maps an entity type name to the database that holds the entity, and so its trail rows. Defaulted:
/// without it every row goes to the configured Default source.
/// </param>
internal sealed class AuditTrailWriter(
    IDbContextFactory dbContextFactory,
    IDataSourceResolver dataSourceResolver,
    IOptions<AuditTrailSettings> options,
    TimeProvider timeProvider,
    IEntityDataSourceRegistry? entityDataSources = null) : IAuditTrailWriter
{
    /// <summary>Column width of <c>Operation</c> (the model contributor maps it as varchar(16)).</summary>
    internal const int MaxOperationLength = 16;

    /// <summary>Column width of <c>PropertyName</c>, which holds the name of a note.</summary>
    internal const int MaxNoteNameLength = 128;

    private readonly AuditTrailSettings _settings = options.Value;

    /// <inheritdoc />
    public Task RecordAsync(
        string entityType,
        string entityKey,
        string operation,
        UserIdentifierType? actorId,
        CancellationToken cancellationToken = default) =>
        WriteAsync(entityType, entityKey, operation, actorId, noteName: null, note: null, cancellationToken);

    /// <inheritdoc />
    public Task<bool> RecordWithNoteAsync(
        string entityType,
        string entityKey,
        string operation,
        UserIdentifierType? actorId,
        string noteName,
        string note,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteName);
        ArgumentException.ThrowIfNullOrWhiteSpace(note);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(noteName.Length, MaxNoteNameLength);

        return WriteAsync(entityType, entityKey, operation, actorId, noteName, note, cancellationToken);
    }

    private async Task<bool> WriteAsync(
        string entityType,
        string entityKey,
        string operation,
        UserIdentifierType? actorId,
        string? noteName,
        string? note,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        ArgumentNullException.ThrowIfNull(entityKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);

        // A name too long for the column is a programming error, not something to truncate silently.
        if (operation.Length > MaxOperationLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(operation),
                operation,
                $"An audit-trail operation is at most {MaxOperationLength} characters.");
        }

        if (!_settings.Enabled)
        {
            return false;
        }

        var context = AuditTrailSource.FindContext(entityType, dbContextFactory, dataSourceResolver, entityDataSources, _settings);
        if (context is null)
        {
            return false;
        }

        // EF DbSet.Add is intentionally synchronous (in-memory); AddAsync is only for special value generators (EF guidance).
        context.Set<AuditTrailEntry>().Add(new AuditTrailEntry
        {
            EntityType = ColumnWidth.Truncate(entityType, AuditTrailSaveChangesInterceptor.MaxEntityTypeLength)!,
            EntityKey = ColumnWidth.Truncate(entityKey, AuditTrailSaveChangesInterceptor.MaxKeyLength)!,
            PropertyName = noteName,
            NewValue = note,
            Operation = operation,
            ChangedBy = actorId,
            ChangedOn = timeProvider.GetUtcNow().UtcDateTime,
            CorrelationId = ColumnWidth.Truncate(Activity.Current?.TraceId.ToString(), AuditTrailSaveChangesInterceptor.MaxCorrelationIdLength),
            TenantId = ColumnWidth.Truncate(context.CurrentTenantId, AuditTrailSaveChangesInterceptor.MaxTenantIdLength),
        });

        await context.SaveChangesAsync(actorId, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
