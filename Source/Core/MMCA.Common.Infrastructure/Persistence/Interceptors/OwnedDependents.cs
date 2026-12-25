using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace MMCA.Common.Infrastructure.Persistence.Interceptors;

/// <summary>
/// Reads the owned value objects (an <c>OwnsOne</c> address, an <c>OwnsMoney</c> price) of a tracked
/// owner. EF keeps the owner <see cref="EntityState.Unchanged"/> when only an owned dependent
/// changed, because the change is tracked on the owned entry, so the save interceptors walk from the
/// owner to its owned entries to see the edit.
/// </summary>
internal static class OwnedDependents
{
    /// <summary>
    /// The owned collection items this save deletes. A removed item is no longer in its owner's
    /// collection, so the owner alone does not lead to it; read once per save and passed to
    /// <see cref="HaveChanges"/>, so each owner is not another walk over the whole tracker.
    /// </summary>
    /// <param name="context">The context being saved; change detection has already run.</param>
    /// <returns>The entries of the removed items, empty for almost every save.</returns>
    internal static IReadOnlyList<EntityEntry> RemovedItems(DbContext context) =>
        [.. context.ChangeTracker.Entries().Where(IsRemovedItem)];

    /// <summary>The removed items that belonged to one owned collection of one owner.</summary>
    /// <param name="owner">The owner entry.</param>
    /// <param name="collection">The owner's collection.</param>
    /// <param name="removedItems">Every removed item of the save (<see cref="RemovedItems"/>).</param>
    /// <returns>The entries of the items removed from that collection.</returns>
    internal static IEnumerable<EntityEntry> RemovedFrom(
        EntityEntry owner,
        CollectionEntry collection,
        IReadOnlyList<EntityEntry> removedItems) =>
        collection.Metadata is INavigation { ForeignKey: { IsOwnership: true } ownership }
            ? removedItems.Where(item => item.Metadata == ownership.DeclaringEntityType && BelongsTo(item, owner, ownership))
            : [];

    /// <summary>
    /// Whether any owned reference or owned collection item of <paramref name="entry"/> is being
    /// inserted, updated or deleted in this save.
    /// </summary>
    /// <remarks>
    /// An optional owned reference set to <see langword="null"/> leaves no target entry to read, so
    /// clearing one is not detected here; replacing or editing one is.
    /// </remarks>
    /// <param name="entry">The owner entry.</param>
    /// <param name="removedItems">Every removed item of the save (<see cref="RemovedItems"/>).</param>
    /// <returns><see langword="true"/> when an owned dependent carries a pending change.</returns>
    internal static bool HaveChanges(EntityEntry entry, IReadOnlyList<EntityEntry> removedItems) =>
        entry.References.Any(IsChangedOwnedReference)
        || entry.Collections.Any(collection =>
            HasChangedOwnedItem(entry.Context, collection)
            || RemovedFrom(entry, collection, removedItems).Any());

    /// <summary>Whether an entry is an owned collection item this save deletes.</summary>
    private static bool IsRemovedItem(EntityEntry entry) =>
        entry.State == EntityState.Deleted && entry.Metadata.FindOwnership() is { IsUnique: false };

    /// <summary>Whether a reference navigation targets an owned type whose entry carries a change.</summary>
    private static bool IsChangedOwnedReference(ReferenceEntry reference) =>
        reference.Metadata.TargetEntityType.IsOwned()
        && reference.TargetEntry is { State: EntityState.Added or EntityState.Modified or EntityState.Deleted };

    /// <summary>Whether an owned collection holds an item whose entry carries a change.</summary>
    private static bool HasChangedOwnedItem(DbContext context, CollectionEntry collection) =>
        collection.Metadata.TargetEntityType.IsOwned()
        && collection.CurrentValue is { } items
        && items.Cast<object?>().Any(item => item is not null && context.Entry(item).State != EntityState.Unchanged);

    /// <summary>
    /// Whether a removed item pointed at this owner. The original value is compared, because removing
    /// the item from the collection clears its reference to the owner.
    /// </summary>
    private static bool BelongsTo(EntityEntry item, EntityEntry owner, IForeignKey ownership) =>
        ownership.Properties
            .Zip(ownership.PrincipalKey.Properties)
            .All(pair => Equals(item.Property(pair.First).OriginalValue, owner.Property(pair.Second).CurrentValue));
}
