using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Domain.Privacy;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Encryption;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Scheduling;

namespace MMCA.Common.Infrastructure.Persistence.AuditTrail;

/// <summary>
/// EF Core interceptor that records a field-level change history for every entity marked with
/// <see cref="IAuditedEntity"/>, writing <see cref="AuditTrailEntry"/> rows in the <b>same
/// transaction</b> as the change they describe (the outbox precedent: a trail that can be committed
/// without its data, or the other way round, is worse than no trail).
/// </summary>
/// <remarks>
/// <para>
/// <b>Position in the pipeline.</b> Registered last, after
/// <see cref="Interceptors.AuditSaveChangesInterceptor"/> and
/// <see cref="Interceptors.DomainEventSaveChangesInterceptor"/>, so the values it captures are the
/// final ones: the audit stamps (<c>LastModifiedBy/On</c>) are already written when the diff runs.
/// Its own rows, and the framework's own bookkeeping tables, are never audited.
/// </para>
/// <para>
/// <b>Opt-in twice over.</b> Nothing happens unless the host called <c>AddAuditTrail</c> (this
/// interceptor is resolved with <c>GetService</c>, so its absence is a silent no-op) AND
/// <c>AuditTrail:Enabled</c> mapped the table into the model. Both are checked cheaply per save.
/// </para>
/// <para>
/// <b>Personal data never reaches the table.</b> A property carrying <see cref="PiiAttribute"/>
/// records <see cref="PiiRedactor.RedactedToken"/> on both sides of the change, and so does every
/// column of an owned value object whose navigation on the owner carries it. Redaction happens
/// at capture, not at read, so the trail cannot become a second copy of a data subject's personal
/// data that erasure would have to chase (ADR-005).
/// </para>
/// <para>
/// <b>Credentials never reach the table either.</b> The password hash and salt (and the
/// <c>IsServiceAccount</c> flag) of an entity implementing <see cref="IAuthUser"/>, the two-factor secret and recovery-code hashes of one
/// implementing <see cref="ITwoFactorUserState"/>, and any property carrying <see cref="SensitiveAttribute"/>,
/// record the same token. The consumer marks nothing for the first two: the implementing properties
/// are found through the interface map, so a password change can never write the old and new
/// hash and salt into the trail as hexadecimal.
/// </para>
/// <para>
/// <b>Encrypted columns are redacted too.</b> A property mapped through
/// <see cref="EncryptedStringConverter"/> reaches this interceptor as decrypted plaintext, so it
/// records the token as well, with no attribute needed.
/// </para>
/// <para>
/// <b>Correlation.</b> The row records the ambient <see cref="Activity"/> trace id, not the scoped
/// <c>ICorrelationContext</c>. This interceptor is a singleton, and the only service provider a
/// <see cref="ApplicationDbContext"/> carries is the ROOT provider (contexts are built by the
/// singleton <c>PhysicalDbContextFactory</c>), so a scoped service is not reachable from here and
/// capturing one would be a lifetime bug rather than a feature. The trace id is ambient, is what
/// the telemetry pipeline correlates on, and is the same value
/// <c>CorrelationIdMiddleware</c> itself falls back to when a request carries no
/// <c>X-Correlation-ID</c> header. A caller-supplied header value is therefore NOT recorded;
/// honoring it would only mean reading the correlation id the scoped factory already assigns to
/// the context (<c>ApplicationDbContext.CurrentOutboxOrigin</c>, the same live-accessor shape the
/// context uses for <c>TenantId</c>); the trail does not read it.
/// </para>
/// <para>
/// <b>Tenant.</b> The row records <c>ApplicationDbContext.CurrentTenantId</c>, which does reach this
/// interceptor: it is read off the context rather than off a scoped service, through the live
/// accessor the scoped context factory assigns. It is null in a host that never resolved a tenant.
/// </para>
/// </remarks>
/// <param name="timeProvider">Provides the UTC capture timestamp.</param>
public sealed class AuditTrailSaveChangesInterceptor(TimeProvider timeProvider) : SaveChangesInterceptor
{
    /// <summary>Operation recorded for an inserted entity (one summary row).</summary>
    internal const string OperationAdded = "Added";

    /// <summary>Operation recorded for an updated entity (one row per changed property).</summary>
    internal const string OperationModified = "Modified";

    /// <summary>Operation recorded for a hard-deleted entity (one summary row).</summary>
    internal const string OperationDeleted = "Deleted";

    /// <summary>Column width of <c>EntityType</c>; longer names are truncated to fit.</summary>
    internal const int MaxEntityTypeLength = 256;

    /// <summary>Column width of <c>EntityKey</c> and <c>PropertyName</c>; longer values are truncated to fit.</summary>
    internal const int MaxKeyLength = 128;

    /// <summary>Column width of <c>CorrelationId</c>; longer values are truncated to fit.</summary>
    internal const int MaxCorrelationIdLength = 64;

    /// <summary>Column width of <c>TenantId</c>; longer values are truncated to fit.</summary>
    internal const int MaxTenantIdLength = 64;

    /// <summary>Separator joining the parts of a composite primary key into one <c>EntityKey</c> value.</summary>
    internal const char KeySeparator = '|';
    /// <summary>
    /// The most trail rows one key fix-up statement rewrites. Each row costs two parameters in the
    /// CASE and one in the IN list, so a full batch stays well under SQL Server's 2100-parameter cap
    /// on every engine the trail runs on.
    /// </summary>
    internal const int KeyFixUpBatchSize = 256;

    /// <summary>
    /// Trail rows whose <see cref="AuditTrailEntry.EntityKey"/> could not be known before the save,
    /// keyed by context. Used only by the store-generated-key fix-up below.
    /// </summary>
    private static readonly ConditionalWeakTable<DbContext, List<PendingEntityKey>> PendingKeyTable = [];

    /// <summary>
    /// The rows the most recent capture on a context staged, held by reference. Pending (see
    /// <see cref="StagedCapture.Pending"/>) only between <c>SavingChanges</c> and a completed key
    /// fix-up, so the discard below can tell an abandoned attempt's rows from rows someone else
    /// legitimately added (<see cref="AuditTrailWriter"/>, a data import, a test fixture).
    /// </summary>
    private static readonly ConditionalWeakTable<DbContext, StagedCapture> StagedCaptureTable = [];

    /// <summary>Caches the <see cref="PiiAttribute"/> verdict per (declaring type, property name).</summary>
    private static readonly ConcurrentDictionary<(Type DeclaringType, string PropertyName), bool> PiiCache = new();

    /// <summary>
    /// Caches, per CLR type, the names of the properties that always record the redaction token
    /// whatever their PII marking: the <see cref="IAuthUser"/> and <see cref="ITwoFactorUserState"/>
    /// credential members and every <see cref="SensitiveAttribute"/> property. An empty set is the
    /// cheap common case.
    /// </summary>
    private static readonly ConcurrentDictionary<Type, HashSet<string>> CredentialCache = new();

    /// <summary>
    /// The interfaces whose members carry credential material: the password hash and salt (every
    /// <see cref="IAuthUser"/> member, so the <c>IsServiceAccount</c> flag too), and the two-factor
    /// shared secret and recovery-code hashes.
    /// </summary>
    private static readonly Type[] CredentialInterfaces = [typeof(IAuthUser), typeof(ITwoFactorUserState)];

    /// <summary>
    /// The framework's own bookkeeping entities, which are never audited whatever markers they
    /// carry. Guarding by CLR type rather than by the absence of <see cref="IAuditedEntity"/> keeps
    /// the trail from ever recording its own rows (an unbounded feedback loop) and keeps the outbox,
    /// inbox and job tables out of a history nobody asked for.
    /// </summary>
    private static readonly HashSet<Type> FrameworkEntityTypes =
    [
        typeof(AuditTrailEntry),
        typeof(OutboxMessage),
        typeof(InboxMessage),
        typeof(ScheduledJobEntry),
    ];

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is ApplicationDbContext context)
            CaptureChanges(context);

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        if (eventData.Context is ApplicationDbContext context)
            CaptureChanges(context);

        return base.SavingChanges(eventData, result);
    }

    /// <inheritdoc />
    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is ApplicationDbContext context)
            await ResolveGeneratedKeysAsync(context, cancellationToken).ConfigureAwait(false);

        return await base.SavedChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (eventData.Context is ApplicationDbContext context)
            ResolveGeneratedKeys(context);

        return base.SavedChanges(eventData, result);
    }

    /// <summary>
    /// Indicates whether <paramref name="type"/> is one of the framework's own bookkeeping entities,
    /// which the trail never records.
    /// </summary>
    /// <param name="type">The entity CLR type to test.</param>
    /// <returns><see langword="true"/> when the type must never be audited.</returns>
    internal static bool IsFrameworkEntity(Type type) => FrameworkEntityTypes.Contains(type);

    /// <summary>
    /// Walks the change tracker and adds one <see cref="AuditTrailEntry"/> per changed property
    /// (<c>Modified</c>) or one summary row (<c>Added</c> / <c>Deleted</c>).
    /// </summary>
    private void CaptureChanges(ApplicationDbContext context)
    {
        // Two gates in one lookup: a host that never opted in has no AuditTrailEntry in its model,
        // and neither does Cosmos (which skips the relational tables entirely). Set<AuditTrailEntry>
        // would throw for both, so nothing may run before this check.
        if (context.Model.FindEntityType(typeof(AuditTrailEntry)) is null)
        {
            return;
        }

        DiscardAbandonedCapture(context);

        var capture = new CaptureContext(
            context.CurrentSaveUserId,
            timeProvider.GetUtcNow().UtcDateTime,
            ColumnWidth.Truncate(Activity.Current?.TraceId.ToString(), MaxCorrelationIdLength),
            ColumnWidth.Truncate(context.CurrentTenantId, MaxTenantIdLength),
            []);

        // Snapshot before adding: the rows this method writes land in the same tracker, and
        // enumerating it lazily while adding to it would throw.
        var entries = context.ChangeTracker.Entries().Where(ShouldAudit).ToArray();
        if (entries.Length == 0)
        {
            return;
        }

        List<PendingEntityKey>? pending = null;

        foreach (var entry in entries)
        {
            if (CaptureEntry(context, entry, capture) is { } pendingRow)
            {
                (pending ??= []).Add(pendingRow);
            }
        }

        if (pending is not null)
        {
            PendingKeyTable.AddOrUpdate(context, pending);
        }

        StagedCaptureTable.AddOrUpdate(context, new StagedCapture(capture.Staged));
    }

    /// <summary>
    /// Whether a tracked entry belongs in the trail: it opted in, it is not one of the framework's
    /// own bookkeeping entities, and it is actually being written. An owner left
    /// <see cref="EntityState.Unchanged"/> whose owned value object changed is being written too.
    /// </summary>
    private static bool ShouldAudit(EntityEntry entry) =>
        entry.Entity is IAuditedEntity
        && !IsFrameworkEntity(entry.Metadata.ClrType)
        && IsBeingWritten(entry);

    /// <summary>Whether this save inserts, updates or deletes the entry's row.</summary>
    private static bool IsBeingWritten(EntityEntry entry) => entry.State switch
    {
        EntityState.Added or EntityState.Modified or EntityState.Deleted => true,
        EntityState.Unchanged => OwnedDependents.HaveChanges(entry),
        EntityState.Detached => false,
        _ => false,
    };

    /// <summary>
    /// Records one changed entry: a row per changed property for an update, one summary row for an
    /// insert or a delete.
    /// </summary>
    /// <returns>
    /// The inserted row awaiting a store-generated key, or <see langword="null"/> when the key was
    /// already known (or the entry was not an insert).
    /// </returns>
    private static PendingEntityKey? CaptureEntry(
        ApplicationDbContext context,
        EntityEntry entry,
        CaptureContext capture)
    {
        var entityType = ColumnWidth.Truncate(entry.Metadata.ClrType.FullName ?? entry.Metadata.ClrType.Name, MaxEntityTypeLength)!;
        var entityKey = BuildEntityKey(entry);

        if (entry.State is EntityState.Modified or EntityState.Unchanged)
        {
            CaptureModifiedProperties(context, entry, entityType, entityKey, capture);
            CaptureOwnedChanges(context, entry, entityType, entityKey, capture);
            return null;
        }

        var row = AddRow(context, capture, new AuditTrailEntry
        {
            EntityType = entityType,
            EntityKey = entityKey,
            Operation = entry.State == EntityState.Added ? OperationAdded : OperationDeleted,
            ChangedBy = capture.ChangedBy,
            ChangedOn = capture.ChangedOn,
            CorrelationId = capture.CorrelationId,
            TenantId = capture.TenantId,
        });

        // A store-generated key (the framework's identity columns) does not exist yet at this point:
        // EF holds a temporary sentinel that would make the row unfindable by key. Remember it and
        // rewrite the column once the insert has assigned the real value, always inside the save's
        // transaction (ApplicationDbContext opens one for this case when the caller has none).
        return entry.State == EntityState.Added && HasTemporaryKey(entry)
            ? new PendingEntityKey(row, entry)
            : null;
    }

    /// <summary>
    /// Adds one row per property whose value actually changed. A property EF flagged as modified but
    /// whose value is unchanged (the whole-entity <c>Update</c> idiom) writes nothing: a trail that
    /// records non-changes is noise, and the volume is the reason the feature is opt-in per entity.
    /// A concurrency token is skipped too: on PostgreSQL and SQLite the audit interceptor writes a
    /// fresh <c>RowVersion</c> on every update, so it would add a bookkeeping row to every change.
    /// </summary>
    private static void CaptureModifiedProperties(
        ApplicationDbContext context,
        EntityEntry entry,
        string entityType,
        string entityKey,
        CaptureContext capture)
    {
        // One reflection pass per entity type, cached by the redactor: when nothing on the type is
        // personal data, the per-property attribute lookup below is skipped entirely.
        var typeHasPii = PiiRedactor.HasPii(entry.Metadata.ClrType);
        var credentials = CredentialPropertyNames(entry.Metadata.ClrType);

        foreach (var property in entry.Properties)
        {
            if (!property.IsModified || property.Metadata.IsConcurrencyToken)
            {
                continue;
            }

            var original = property.OriginalValue;
            var current = property.CurrentValue;
            if (ValuesEqual(original, current))
            {
                continue;
            }

            var isRedacted = IsRedacted(property, typeHasPii, credentials);

            AddRow(context, capture, new AuditTrailEntry
            {
                EntityType = entityType,
                EntityKey = entityKey,
                PropertyName = ColumnWidth.Truncate(property.Metadata.Name, MaxKeyLength),
                OldValue = isRedacted ? PiiRedactor.RedactedToken : FormatValue(original),
                NewValue = isRedacted ? PiiRedactor.RedactedToken : FormatValue(current),
                Operation = OperationModified,
                ChangedBy = capture.ChangedBy,
                ChangedOn = capture.ChangedOn,
                CorrelationId = capture.CorrelationId,
                TenantId = capture.TenantId,
            });
        }
    }

    /// <summary>
    /// Adds one row per changed column of each owned value object the owner carries (an
    /// <c>OwnsOne</c> address, an <c>OwnsMoney</c> amount), named <c>Navigation.Property</c> and
    /// recorded under the owner's type and key. EF tracks an owned edit on the owned entry, and a
    /// replaced instance arrives as a new Added entry beside the Deleted one it replaces, so the
    /// previous value is read from that Deleted entry.
    /// </summary>
    /// <remarks>
    /// Clearing an optional owned reference to <see langword="null"/> leaves no owned entry on the
    /// owner's navigation and is not recorded.
    /// </remarks>
    private static void CaptureOwnedChanges(
        ApplicationDbContext context,
        EntityEntry entry,
        string entityType,
        string entityKey,
        CaptureContext capture)
    {
        foreach (var reference in entry.References)
        {
            if (reference.Metadata.TargetEntityType.IsOwned()
                && reference.TargetEntry is { State: EntityState.Added or EntityState.Modified } target)
            {
                CaptureOwnedReference(
                    context,
                    reference.Metadata.Name,
                    IsPiiMember(reference.Metadata.PropertyInfo),
                    target,
                    entityType,
                    entityKey,
                    capture);
            }
        }
    }

    /// <summary>
    /// Adds one row per changed value column of one owned entry, named after its navigation.
    /// </summary>
    /// <remarks>
    /// When the owner marks the navigation itself with <see cref="PiiAttribute"/> (an
    /// <c>[Pii] Address</c> on a customer), every value column of the owned entry records the
    /// redaction token, whether or not the owned type marks its own members.
    /// </remarks>
    private static void CaptureOwnedReference(
        ApplicationDbContext context,
        string navigationName,
        bool navigationIsPii,
        EntityEntry target,
        string entityType,
        string entityKey,
        CaptureContext capture)
    {
        var replaced = target.State == EntityState.Added ? FindReplacedOwnedEntry(context, target) : null;
        var typeHasPii = PiiRedactor.HasPii(target.Metadata.ClrType);
        var credentials = CredentialPropertyNames(target.Metadata.ClrType);

        foreach (var property in target.Properties.Where(p => IsOwnedValueColumn(p.Metadata)))
        {
            var original = target.State == EntityState.Added
                ? replaced?.Property(property.Metadata.Name).OriginalValue
                : property.OriginalValue;
            var current = property.CurrentValue;
            if (ValuesEqual(original, current))
            {
                continue;
            }

            var isRedacted = navigationIsPii || IsRedacted(property, typeHasPii, credentials);

            AddRow(context, capture, new AuditTrailEntry
            {
                EntityType = entityType,
                EntityKey = entityKey,
                PropertyName = ColumnWidth.Truncate($"{navigationName}.{property.Metadata.Name}", MaxKeyLength),
                OldValue = isRedacted ? PiiRedactor.RedactedToken : FormatValue(original),
                NewValue = isRedacted ? PiiRedactor.RedactedToken : FormatValue(current),
                Operation = OperationModified,
                ChangedBy = capture.ChangedBy,
                ChangedOn = capture.ChangedOn,
                CorrelationId = capture.CorrelationId,
                TenantId = capture.TenantId,
            });
        }
    }

    /// <summary>
    /// Whether an owned entry's property is a value the owner exposes, rather than the shadow key it
    /// shares with its owner or a concurrency token.
    /// </summary>
    private static bool IsOwnedValueColumn(Microsoft.EntityFrameworkCore.Metadata.IProperty property) =>
        !property.IsKey() && !property.IsForeignKey() && !property.IsConcurrencyToken;

    /// <summary>
    /// Finds the Deleted owned entry a newly Added one replaces: same owned entity type, same key
    /// (an owned reference shares its owner's key). Null when the owned value is new, not replaced.
    /// </summary>
    private static EntityEntry? FindReplacedOwnedEntry(ApplicationDbContext context, EntityEntry added)
    {
        var key = added.Metadata.FindPrimaryKey();
        if (key is null)
        {
            return null;
        }

        foreach (var candidate in context.ChangeTracker.Entries())
        {
            if (candidate.State == EntityState.Deleted
                && candidate.Metadata == added.Metadata
                && key.Properties.All(k => Equals(candidate.Property(k.Name).CurrentValue, added.Property(k.Name).CurrentValue)))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Tracks one trail row for insertion in the current save. Mutation is <c>Add</c> only: the save
    /// runs under <c>DetectChangesOnce</c> with automatic detection off, and <c>Add</c> takes effect
    /// on the entry immediately. The row is also recorded on the capture, so an abandoned save
    /// detaches exactly the rows this capture staged.
    /// </summary>
    private static AuditTrailEntry AddRow(ApplicationDbContext context, CaptureContext capture, AuditTrailEntry row)
    {
        // EF DbSet.Add is intentionally synchronous (in-memory); AddAsync is only for special value generators (EF guidance).
        context.Set<AuditTrailEntry>().Add(row);
        capture.Staged.Add(row);
        return row;
    }

    /// <summary>
    /// Detaches the trail rows written by a capture whose save never completed. An execution
    /// strategy that retries a failed save re-runs <c>SavingChanges</c> against a tracker that still
    /// holds the previous attempt's Added rows, so without this a retried operation writes one trail
    /// row per attempt.
    /// </summary>
    private static void DiscardAbandonedCapture(ApplicationDbContext context)
    {
        if (!StagedCaptureTable.TryGetValue(context, out var previous))
        {
            return;
        }

        StagedCaptureTable.Remove(context);

        // Only when that capture never completed. A completed one leaves nothing to discard.
        if (!previous.Pending)
        {
            return;
        }

        PendingKeyTable.Remove(context);

        // Only the rows that capture staged, matched by reference. This interceptor is not the only
        // writer of trail rows: AuditTrailWriter adds explicit event rows on the same context, and a
        // caller may add rows deliberately (a data import, a test fixture). Those are still owed by
        // the operation, so a retry must save them once rather than lose them.
        foreach (var row in previous.Rows)
        {
            var entry = context.Entry(row);
            if (entry.State == EntityState.Added)
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    /// <summary>
    /// Rewrites the <c>EntityKey</c> of rows captured before a store-generated key existed, now that
    /// the insert has assigned one. Set-based: one <c>ExecuteUpdate</c> per batch of up to
    /// <see cref="KeyFixUpBatchSize"/> rows, whose value is a CASE on the row id (each row gets its
    /// own key value), so a bulk insert of N audited identity-keyed rows costs N / batch statements
    /// rather than N. Like <c>OutboxFinalizer</c>, it bypasses the change tracker and the interceptor
    /// pipeline, and it runs inside the save's transaction: the caller's when one is open, otherwise
    /// the one <see cref="ApplicationDbContext"/> opens for exactly this case
    /// (<see cref="HasPendingGeneratedKeys"/>), so the trail row and its key commit together.
    /// </summary>
    /// <remarks>
    /// The staged capture stops being pending only once the fix-up succeeded: a fix-up that throws
    /// leaves it pending, so the next capture on this context (an execution-strategy retry, or the caller's own) discards
    /// the staged rows instead of writing them twice.
    /// </remarks>
    private static async Task ResolveGeneratedKeysAsync(ApplicationDbContext context, CancellationToken cancellationToken)
    {
        var fixes = TakeKeyFixes(context);

        foreach (var batch in fixes.Chunk(KeyFixUpBatchSize))
        {
            var (ids, value) = BuildKeyFixUp(batch);
            await context.Set<AuditTrailEntry>()
                .Where(r => ids.Contains(r.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.EntityKey, value), cancellationToken)
                .ConfigureAwait(false);
        }

        CompleteKeyFixUp(context, fixes);
    }

    /// <summary>
    /// Synchronous counterpart of <see cref="ResolveGeneratedKeysAsync"/> for the
    /// <c>SaveChanges</c> path.
    /// </summary>
    private static void ResolveGeneratedKeys(ApplicationDbContext context)
    {
        var fixes = TakeKeyFixes(context);

        foreach (var batch in fixes.Chunk(KeyFixUpBatchSize))
        {
            var (ids, value) = BuildKeyFixUp(batch);
            context.Set<AuditTrailEntry>()
                .Where(r => ids.Contains(r.Id))
                .ExecuteUpdate(s => s.SetProperty(r => r.EntityKey, value));
        }

        CompleteKeyFixUp(context, fixes);
    }

    /// <summary>
    /// Whether a save on <paramref name="context"/> is about to stage trail rows whose key the
    /// database assigns during the insert, so the fix-up after it must share a transaction with the
    /// insert. <see cref="ApplicationDbContext"/> asks this before a save that has no transaction of
    /// its own; the answer mirrors exactly what <c>CaptureChanges</c> will remember as pending.
    /// </summary>
    /// <param name="context">The context about to save; change detection has already run.</param>
    /// <returns><see langword="true"/> when the trail is mapped and an audited insert has a temporary key.</returns>
    internal static bool HasPendingGeneratedKeys(ApplicationDbContext context) =>
        context.Model.FindEntityType(typeof(AuditTrailEntry)) is not null
        && context.ChangeTracker.Entries().Any(entry =>
            entry.State == EntityState.Added
            && entry.Entity is IAuditedEntity
            && !IsFrameworkEntity(entry.Metadata.ClrType)
            && HasTemporaryKey(entry));

    /// <summary>
    /// Re-arms the discard of staged trail rows after a save that failed past <c>SavedChanges</c>
    /// (the commit of the transaction <see cref="ApplicationDbContext"/> opened, or anything after
    /// the fix-up): the rows are still tracked as Added, so the next capture must detach them rather
    /// than write them a second time. Only the last capture's own rows are re-armed; a row another
    /// writer added stays for the retry to save.
    /// </summary>
    /// <param name="context">The context whose save failed.</param>
    internal static void MarkCaptureAbandoned(ApplicationDbContext context)
    {
        if (StagedCaptureTable.TryGetValue(context, out var staged)
            && staged.Rows.Exists(row => context.Entry(row).State == EntityState.Added))
        {
            staged.Pending = true;
        }
    }

    /// <summary>
    /// Takes the rows captured with a temporary key off the context and pairs each with the key the
    /// insert assigned, skipping any whose key did not change.
    /// </summary>
    private static KeyFix[] TakeKeyFixes(ApplicationDbContext context)
    {
        if (!PendingKeyTable.TryGetValue(context, out var pending))
        {
            return [];
        }

        PendingKeyTable.Remove(context);

        return [.. pending
            .Select(item => new KeyFix(item.Row, BuildEntityKey(item.Entry)))
            .Where(fix => !string.Equals(fix.Key, fix.Row.EntityKey, StringComparison.Ordinal))];
    }

    /// <summary>
    /// Builds one batch's statement parts: the ids the update is restricted to, and the value
    /// <c>CASE WHEN Id = @id1 THEN @key1 WHEN Id = @id2 THEN @key2 ... ELSE EntityKey END</c>.
    /// </summary>
    /// <remarks>
    /// Every id and key reaches SQL as a parameter (a member read off a boxed value, which EF
    /// parameterizes like a captured local), never as a literal, so the statement text is reused.
    /// The batch is padded to the next power of two by repeating its last row (a duplicate WHEN arm
    /// and a duplicate IN value change nothing), which bounds the number of distinct statement
    /// shapes, and therefore of compiled queries in EF's cache, to a handful. EF flattens the nested
    /// conditional into one CASE, so the depth of the expression is not a nesting depth in SQL.
    /// </remarks>
    private static (Guid[] Ids, Expression<Func<AuditTrailEntry, string>> Value) BuildKeyFixUp(KeyFix[] batch)
    {
        var size = (int)Math.Min(BitOperations.RoundUpToPowerOf2((uint)batch.Length), KeyFixUpBatchSize);
        var padded = new KeyFix[size];
        for (var index = 0; index < size; index++)
        {
            padded[index] = batch[Math.Min(index, batch.Length - 1)];
        }

        var row = Expression.Parameter(typeof(AuditTrailEntry), "r");
        var id = Expression.Property(row, nameof(AuditTrailEntry.Id));
        Expression value = Expression.Property(row, nameof(AuditTrailEntry.EntityKey));

        for (var index = padded.Length - 1; index >= 0; index--)
        {
            value = Expression.Condition(
                Expression.Equal(id, AsSqlParameter(padded[index].Row.Id)),
                AsSqlParameter(padded[index].Key),
                value);
        }

        return ([.. padded.Select(fix => fix.Row.Id)], Expression.Lambda<Func<AuditTrailEntry, string>>(value, row));
    }

    /// <summary>A member read off a boxed value, which EF turns into a SQL parameter.</summary>
    private static MemberExpression AsSqlParameter<T>(T value) =>
        Expression.Field(Expression.Constant(new StrongBox<T>(value)), nameof(StrongBox<>.Value));

    /// <summary>
    /// Brings every tracked row in line with the key just written, then marks the capture complete:
    /// only now is nothing staged by it at risk of being written twice.
    /// </summary>
    private static void CompleteKeyFixUp(ApplicationDbContext context, KeyFix[] fixes)
    {
        foreach (var fix in fixes)
        {
            SyncTrackedKey(context, fix.Row, fix.Key);
        }

        // The rows stay recorded (not pending) so a failure past this point, such as the commit of
        // the transaction ApplicationDbContext opened, can re-arm the discard for exactly them.
        if (StagedCaptureTable.TryGetValue(context, out var staged))
        {
            staged.Pending = false;
        }
    }
    /// <summary>
    /// Brings the tracked instance in line with the value just written by <c>ExecuteUpdate</c>, which
    /// bypasses the change tracker. The snapshot write keeps that CLR assignment from being detected
    /// as a change, so a later save on the same context does not re-issue the update. The
    /// original-value write must precede clearing <c>IsModified</c>: clearing the flag reverts the
    /// current value to the original.
    /// </summary>
    private static void SyncTrackedKey(ApplicationDbContext context, AuditTrailEntry row, string resolvedKey)
    {
        var entry = context.Entry(row);
        row.EntityKey = resolvedKey;

        // A save that defers acceptance (the transaction ApplicationDbContext opens for the fix-up)
        // still holds the row as Added here; accepting it after the commit snapshots this value.
        if (entry.State == EntityState.Added)
        {
            return;
        }

        var property = entry.Property(nameof(AuditTrailEntry.EntityKey));
        property.OriginalValue = resolvedKey;
        property.IsModified = false;
    }

    /// <summary>
    /// Whether any part of this entry's primary key is still a temporary value, i.e. the database
    /// assigns it during the insert.
    /// </summary>
    private static bool HasTemporaryKey(EntityEntry entry)
    {
        var key = entry.Metadata.FindPrimaryKey();
        if (key is null)
        {
            return false;
        }

        foreach (var property in key.Properties)
        {
            if (entry.Property(property.Name).IsTemporary)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Renders the entry's primary key as one invariant string, joining the parts of a composite key
    /// with <see cref="KeySeparator"/> in the model's key order. A keyless entity yields an empty
    /// string rather than throwing: it is still worth recording that it changed.
    /// </summary>
    private static string BuildEntityKey(EntityEntry entry)
    {
        var key = entry.Metadata.FindPrimaryKey();
        if (key is null)
        {
            return string.Empty;
        }

        var parts = key.Properties
            .Select(property => FormatValue(entry.Property(property.Name).CurrentValue) ?? string.Empty);

        return ColumnWidth.Truncate(string.Join(KeySeparator, parts), MaxKeyLength)!;
    }

    /// <summary>
    /// Whether a changed property records the redaction token instead of its values: personal data,
    /// a credential, or a column encrypted at rest. The last needs no marker: the change tracker
    /// hands this interceptor the model-side (decrypted) value of a property stored through an
    /// <see cref="EncryptedStringConverter"/>, so recording it would put in clear text exactly what
    /// the column encrypts.
    /// </summary>
    private static bool IsRedacted(PropertyEntry property, bool typeHasPii, HashSet<string> credentials) =>
        typeHasPii && IsPiiProperty(property)
        || credentials.Contains(property.Metadata.Name)
        || property.Metadata.GetValueConverter() is EncryptedStringConverter;

    /// <summary>Whether the CLR property behind an EF property carries <see cref="PiiAttribute"/>.</summary>
    /// <remarks>
    /// A shadow property has no <see cref="System.Reflection.PropertyInfo"/> and therefore cannot
    /// carry the attribute, so it is never treated as personal data.
    /// </remarks>
    private static bool IsPiiProperty(PropertyEntry property) => IsPiiMember(property.Metadata.PropertyInfo);

    /// <summary>
    /// Whether a CLR property (a mapped column, or the owner's navigation to an owned type) carries
    /// <see cref="PiiAttribute"/>. A member with no <see cref="PropertyInfo"/> (a shadow property, a
    /// field-only navigation) cannot carry the attribute and answers false.
    /// </summary>
    private static bool IsPiiMember(PropertyInfo? info)
    {
        if (info?.DeclaringType is null)
        {
            return false;
        }

        return PiiCache.GetOrAdd(
            (info.DeclaringType, info.Name),
            // Attribute.IsDefined walks an override back to the base declaration (the PropertyInfo
            // instance method ignores inherit for properties), matching PiiRedactor.
            static (_, propertyInfo) => Attribute.IsDefined(propertyInfo, typeof(PiiAttribute), inherit: true),
            info);
    }

    /// <summary>
    /// The names of the properties of <paramref name="clrType"/> whose values are credentials: the
    /// members implementing <see cref="IAuthUser"/> or <see cref="ITwoFactorUserState"/> (resolved
    /// through the interface map, so an implementation inherited from a base class is found too) and
    /// every property carrying <see cref="SensitiveAttribute"/>. Computed once per type.
    /// </summary>
    private static HashSet<string> CredentialPropertyNames(Type clrType) =>
        CredentialCache.GetOrAdd(clrType, static type =>
        {
            var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public);
            var names = new HashSet<string>(StringComparer.Ordinal);

            foreach (var credentialInterface in CredentialInterfaces.Where(i => i.IsAssignableFrom(type)))
            {
                var map = type.GetInterfaceMap(credentialInterface);
                names.UnionWith(map.InterfaceMethods
                    .Zip(map.TargetMethods)
                    .Where(pair => !IsAuditedStateGetter(pair.First))
                    .Select(pair => Array.Find(properties, p => p.GetMethod?.MethodHandle == pair.Second.MethodHandle)?.Name)
                    .OfType<string>());

                // An explicit implementation is a private, differently named property that EF does
                // not map; a mapped column then carries the interface member's own name.
                names.UnionWith(credentialInterface.GetProperties()
                    .Where(member => !IsAuditedState(member.Name))
                    .Select(member => member.Name));
            }

            names.UnionWith(properties
                .Where(property => Attribute.IsDefined(property, typeof(SensitiveAttribute), inherit: true))
                .Select(property => property.Name));

            return names;
        });

    /// <summary>
    /// Whether a credential-interface member is state rather than secret material, and so stays
    /// readable in the trail: whether the second factor is on is exactly what an administrator
    /// reviewing an account's history needs to see change.
    /// </summary>
    private static bool IsAuditedState(string memberName) =>
        string.Equals(memberName, nameof(ITwoFactorUserState.IsTwoFactorEnabled), StringComparison.Ordinal);

    /// <summary>Whether an interface accessor is the getter of an <see cref="IsAuditedState"/> member.</summary>
    private static bool IsAuditedStateGetter(MethodInfo interfaceMethod) =>
        interfaceMethod.Name.StartsWith("get_", StringComparison.Ordinal) && IsAuditedState(interfaceMethod.Name[4..]);

    /// <summary>
    /// Renders a value for storage. Culture-invariant on purpose: a trail read years later, or on a
    /// replica with a different locale, must show the value that was written. A byte array (a hash,
    /// a salt) renders as hexadecimal, because the invariant <c>Convert.ToString</c> would record
    /// its type name on both sides and lose the change.
    /// </summary>
    private static string? FormatValue(object? value) => value switch
    {
        null => null,
        byte[] bytes => Convert.ToHexString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Compares two property values structurally. Byte arrays (row versions, hashes) need explicit
    /// handling: reference equality would report every save as a change.
    /// </summary>
    private static bool ValuesEqual(object? original, object? current)
    {
        if (original is null || current is null)
        {
            return original is null && current is null;
        }

        if (original is byte[] originalBytes && current is byte[] currentBytes)
        {
            return originalBytes.AsSpan().SequenceEqual(currentBytes);
        }

        return original.Equals(current);
    }

    /// <summary>The values every row of one save shares.</summary>
    /// <param name="ChangedBy">The user the save runs as, or null.</param>
    /// <param name="ChangedOn">The UTC capture instant.</param>
    /// <param name="CorrelationId">The ambient trace identifier, or null.</param>
    /// <param name="TenantId">The tenant the saving scope resolved, or null for a system save.</param>
    /// <param name="Staged">Every trail row this capture adds, recorded by reference as it is added.</param>
    private readonly record struct CaptureContext(
        UserIdentifierType? ChangedBy,
        DateTime ChangedOn,
        string? CorrelationId,
        string? TenantId,
        List<AuditTrailEntry> Staged);

    /// <summary>The trail rows one capture staged on a context, and whether its save is still outstanding.</summary>
    /// <param name="rows">The rows the capture added, by reference.</param>
    private sealed class StagedCapture(List<AuditTrailEntry> rows)
    {
        /// <summary>Gets the rows the capture added, by reference.</summary>
        public List<AuditTrailEntry> Rows { get; } = rows;

        /// <summary>
        /// Gets or sets a value indicating whether the save that staged <see cref="Rows"/> has not
        /// completed, so the next capture must detach whichever of them are still Added.
        /// </summary>
        public bool Pending { get; set; } = true;
    }

    /// <summary>A trail row awaiting the store-generated key of the entity it describes.</summary>
    /// <param name="Row">The tracked trail row whose <c>EntityKey</c> must be rewritten.</param>
    /// <param name="Entry">The audited entry whose key the database assigns during the insert.</param>
    private sealed record PendingEntityKey(AuditTrailEntry Row, EntityEntry Entry);

    /// <summary>A trail row and the key the insert assigned to the entity it describes.</summary>
    /// <param name="Row">The tracked trail row whose <c>EntityKey</c> is rewritten.</param>
    /// <param name="Key">The resolved key.</param>
    private sealed record KeyFix(AuditTrailEntry Row, string Key);
}
