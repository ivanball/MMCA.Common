namespace MMCA.Common.Shared.DTOs;

/// <summary>
/// One soft-deleted ("removed") entity as the removed-rows read returns it: the entity's own DTO
/// plus when it was removed and by whom, which the entity's DTO does not carry.
/// </summary>
/// <typeparam name="TEntityDTO">The DTO of the removed entity.</typeparam>
public sealed record RemovedEntityDTO<TEntityDTO>
{
    /// <summary>Gets the removed entity, mapped exactly as the entity's ordinary reads map it.</summary>
    public required TEntityDTO Item { get; init; }

    /// <summary>
    /// Gets the UTC time of the removal, or <see langword="null"/> for a row removed before the
    /// framework stamped removals.
    /// </summary>
    public DateTime? DeletedOn { get; init; }

    /// <summary>
    /// Gets the identifier of the user who removed the entity, or <see langword="null"/> when the
    /// removal had no user (a system removal, or a row removed before removals were stamped).
    /// </summary>
    public UserIdentifierType? DeletedBy { get; init; }
}
