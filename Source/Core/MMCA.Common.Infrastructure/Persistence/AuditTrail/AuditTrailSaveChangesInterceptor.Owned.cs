using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Privacy;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;

namespace MMCA.Common.Infrastructure.Persistence.AuditTrail;

/// <content>
/// Owned value objects and owned collections: their columns are recorded under their owner, as a
/// change of the owner.
/// </content>
public sealed partial class AuditTrailSaveChangesInterceptor
{
    /// <summary>
    /// Adds one row per changed column of what the owner owns, recorded under the owner's type and key:
    /// an owned value object (an <c>OwnsOne</c> address, an <c>OwnsMoney</c> amount) as
    /// <c>Navigation.Property</c>, and an item added to, edited in or removed from an owned collection
    /// as <c>Navigation[key].Property</c>.
    /// </summary>
    /// <remarks>
    /// Two changes are not recorded: clearing an optional owned reference to <see langword="null"/>,
    /// which leaves no owned entry on the owner's navigation, and a value object nested inside another
    /// owned type, because only what the audited entity itself owns is walked.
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
                var replaced = target.State == EntityState.Added ? FindReplacedOwnedEntry(context, target) : null;
                CaptureOwnedColumns(context, NavigationOf(reference), target, replaced, entityType, entityKey, capture);
            }
        }

        foreach (var collection in OwnedCollectionsOf(entry))
        {
            CaptureOwnedItems(context, entry, collection, entityType, entityKey, capture);
        }
    }

    /// <summary>
    /// Records the added, edited and removed items of one owned collection. An item removed and added
    /// again under the same key (the whole-list replacement idiom) is one edit, not two changes.
    /// </summary>
    private static void CaptureOwnedItems(
        ApplicationDbContext context,
        EntityEntry entry,
        CollectionEntry collection,
        string entityType,
        string entityKey,
        CaptureContext capture)
    {
        var navigation = NavigationOf(collection);
        var removed = OwnedDependents.RemovedFrom(entry, collection, capture.RemovedItems).ToList();

        foreach (var item in ItemsOf(collection).Where(i => i.State is EntityState.Added or EntityState.Modified))
        {
            var replaced = item.State == EntityState.Added ? removed.Find(candidate => HasSameKey(candidate, item)) : null;
            if (replaced is not null)
            {
                removed.Remove(replaced);
            }

            CaptureOwnedColumns(context, navigation, item, replaced, entityType, entityKey, capture);
        }

        foreach (var item in removed)
        {
            CaptureOwnedColumns(context, navigation, item, replaced: null, entityType, entityKey, capture);
        }
    }

    /// <summary>
    /// Adds one row per changed value column of one owned entry. EF tracks an owned edit on the owned
    /// entry, and a replaced instance arrives as a new Added entry beside the Deleted one it replaces,
    /// so the previous value is read from that Deleted entry.
    /// </summary>
    /// <remarks>
    /// When the owner marks the navigation itself with <see cref="PiiAttribute"/> (an
    /// <c>[Pii] Address</c> on a customer), every value column of the owned entry records the
    /// redaction token, whether or not the owned type marks its own members.
    /// </remarks>
    private static void CaptureOwnedColumns(
        ApplicationDbContext context,
        OwnedNavigation navigation,
        EntityEntry target,
        EntityEntry? replaced,
        string entityType,
        string entityKey,
        CaptureContext capture)
    {
        var typeHasPii = PiiRedactor.HasPii(target.Metadata.ClrType);
        var credentials = CredentialPropertyNames(target.Metadata.ClrType);
        var awaitsKey = AwaitsKey(target, navigation);

        foreach (var property in target.Properties.Where(p => IsOwnedValueColumn(p.Metadata, navigation)))
        {
            var (original, current) = OwnedValues(target, replaced, property);
            if (ValuesEqual(original, current))
            {
                continue;
            }

            var isRedacted = navigation.IsPii || IsRedacted(property, typeHasPii, credentials);
            var column = new OwnedColumn(navigation, property.Metadata.Name);
            var row = AddRow(context, capture, new AuditTrailEntry
            {
                EntityType = entityType,
                EntityKey = entityKey,
                PropertyName = OwnedColumnName(target, column),
                OldValue = isRedacted ? PiiRedactor.RedactedToken : FormatValue(original),
                NewValue = isRedacted ? PiiRedactor.RedactedToken : FormatValue(current),
                Operation = OperationModified,
                ChangedBy = capture.ChangedBy,
                ChangedOn = capture.ChangedOn,
                CorrelationId = capture.CorrelationId,
                TenantId = capture.TenantId,
            });

            if (awaitsKey)
            {
                capture.Pending.Add(new PendingKey(row, target, column));
            }
        }
    }

    /// <summary>
    /// The values of one owned column before and after the save: an added entry had only what the one it
    /// replaces held, and a removed item keeps its old values and has no new ones.
    /// </summary>
    private static (object? Original, object? Current) OwnedValues(
        EntityEntry target,
        EntityEntry? replaced,
        PropertyEntry property) => target.State switch
        {
            EntityState.Added => (replaced?.Property(property.Metadata.Name).OriginalValue, property.CurrentValue),
            EntityState.Deleted => (property.OriginalValue, null),
            EntityState.Modified or EntityState.Unchanged or EntityState.Detached => (property.OriginalValue, property.CurrentValue),
            _ => (property.OriginalValue, property.CurrentValue),
        };

    /// <summary>
    /// Whether an owned entry's property is a value the owner exposes, rather than the key it shares
    /// with its owner or a concurrency token. An item's own key is a value too when the application
    /// assigns it (a tag, a currency code): an item made of nothing else would leave no row at all.
    /// </summary>
    private static bool IsOwnedValueColumn(IProperty property, OwnedNavigation navigation)
    {
        if (property.IsConcurrencyToken)
        {
            return false;
        }

        return navigation.IsCollection
            ? !IsOwnerKeyPart(property) && (!property.IsPrimaryKey() || property.ValueGenerated == ValueGenerated.Never)
            : !property.IsKey() && !property.IsForeignKey();
    }

    /// <summary>Whether an owned entry's property points at its owner.</summary>
    private static bool IsOwnerKeyPart(IProperty property) =>
        property.GetContainingForeignKeys().Any(foreignKey => foreignKey.IsOwnership);

    /// <summary>
    /// Finds the Deleted owned entry a newly Added one replaces: same owned entity type, same key
    /// (an owned reference shares its owner's key). Null when the owned value is new, not replaced.
    /// </summary>
    private static EntityEntry? FindReplacedOwnedEntry(ApplicationDbContext context, EntityEntry added) =>
        context.ChangeTracker.Entries().FirstOrDefault(candidate =>
            candidate.State == EntityState.Deleted
            && candidate.Metadata == added.Metadata
            && HasSameKey(candidate, added));

    /// <summary>Whether two entries of one entity type carry the same primary key.</summary>
    private static bool HasSameKey(EntityEntry first, EntityEntry second) =>
        first.Metadata.FindPrimaryKey() is { } key
        && key.Properties.All(k => Equals(first.Property(k.Name).CurrentValue, second.Property(k.Name).CurrentValue));

    /// <summary>The tracked entries of the items an owned collection holds now.</summary>
    private static IEnumerable<EntityEntry> ItemsOf(CollectionEntry collection) =>
        collection.CurrentValue is { } items
            ? items.OfType<object>().Select(collection.EntityEntry.Context.Entry)
            : [];

    /// <summary>
    /// Names a column of an owned value object, <c>Address.City</c>, or of an owned item,
    /// <c>Lines[42].Sku</c>, so two items changed in one save can be
    /// told apart. The key is the item's own part of its primary key, never the owner's, which the row
    /// already carries as its <c>EntityKey</c>. A key too long for the column is cut; the column name
    /// never is.
    /// </summary>
    /// <remarks>
    /// An item's name stays <c>Lines.Sku</c> when there is no key to show: one the database has not assigned
    /// yet (the fix-up after the insert then writes the full name, exactly as it does an entity's key),
    /// or one that is itself redacted, because a name must not carry what the values hide.
    /// </remarks>
    private static string OwnedColumnName(EntityEntry target, OwnedColumn column)
    {
        var suffix = string.Concat(".", column.Name);
        var keys = OwnKeyParts(target);
        if (ShowsKey(target, keys, column.Navigation) && !keys.Any(key => key.IsTemporary))
        {
            var key = string.Join(KeySeparator, keys.Select(part => FormatValue(part.CurrentValue)));
            var room = MaxKeyLength - column.Navigation.Name.Length - suffix.Length - 2;
            if (room > 0)
            {
                return $"{column.Navigation.Name}[{ColumnWidth.Truncate(key, room)}]{suffix}";
            }
        }

        var prefix = ColumnWidth.Truncate(column.Navigation.Name, Math.Max(MaxKeyLength - suffix.Length, 0));
        return ColumnWidth.Truncate(string.Concat(prefix, suffix), MaxKeyLength)!;
    }

    /// <summary>Whether an audited owner's collection holds an added item whose key the database assigns.</summary>
    private static bool HasItemAwaitingKey(EntityEntry entry) =>
        OwnedCollectionsOf(entry).Any(collection => ItemsOf(collection).Any(item => AwaitsKey(item, NavigationOf(collection))));

    /// <summary>The owner's navigations to owned collections.</summary>
    private static IEnumerable<CollectionEntry> OwnedCollectionsOf(EntityEntry entry) =>
        entry.Collections.Where(collection => collection.Metadata.TargetEntityType.IsOwned());

    /// <summary>Whether the names of an added item's rows are completed after the insert.</summary>
    private static bool AwaitsKey(EntityEntry item, OwnedNavigation navigation)
    {
        if (item.State != EntityState.Added)
        {
            return false;
        }

        var keys = OwnKeyParts(item);
        return keys.Any(key => key.IsTemporary) && ShowsKey(item, keys, navigation);
    }

    /// <summary>
    /// The parts of an owned entry's primary key that are not its owner's key. An owned reference
    /// normally has none, because it shares its owner's.
    /// </summary>
    private static PropertyEntry[] OwnKeyParts(EntityEntry item) =>
        item.Metadata.FindPrimaryKey() is { } key
            ? [.. key.Properties.Where(property => !IsOwnerKeyPart(property)).Select(item.Property)]
            : [];

    /// <summary>
    /// Whether an entry is an item whose key may appear in the clear: no part of it is redacted, and under a navigation
    /// marked <see cref="PiiAttribute"/> no part of it is a value the application assigned (an e-mail
    /// address used as the key is personal data, a generated number is not).
    /// </summary>
    private static bool ShowsKey(EntityEntry item, PropertyEntry[] keys, OwnedNavigation navigation)
    {
        var typeHasPii = PiiRedactor.HasPii(item.Metadata.ClrType);
        var credentials = CredentialPropertyNames(item.Metadata.ClrType);

        return navigation.IsCollection
            && keys.Length > 0
            && !Array.Exists(keys, key =>
                IsRedacted(key, typeHasPii, credentials)
                || navigation.IsPii && key.Metadata.ValueGenerated == ValueGenerated.Never);
    }

    private static OwnedNavigation NavigationOf(NavigationEntry navigation) =>
        new(navigation.Metadata.Name, IsPiiMember(navigation.Metadata.PropertyInfo), navigation is CollectionEntry);

    /// <summary>An owner's navigation to an owned type.</summary>
    /// <param name="Name">The navigation's name.</param>
    /// <param name="IsPii">Whether the owner marks it with <see cref="PiiAttribute"/>.</param>
    /// <param name="IsCollection">Whether it is an owned collection rather than an owned reference.</param>
    private readonly record struct OwnedNavigation(string Name, bool IsPii, bool IsCollection);

    /// <summary>One column of an owned type, reached through its owner's navigation.</summary>
    /// <param name="Navigation">The navigation.</param>
    /// <param name="Name">The property's name on the owned type.</param>
    private readonly record struct OwnedColumn(OwnedNavigation Navigation, string Name);
}
