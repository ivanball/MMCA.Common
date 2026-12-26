namespace MMCA.Common.Application.Interfaces;

/// <summary>
/// Whether the store every service shares holds a cross-service key (<see cref="CrossServiceCacheKeys"/>),
/// <b>throwing when that store cannot be read</b>.
/// </summary>
/// <remarks>
/// For a caller that must know the difference between "not there" and "could not be read". The reads of
/// <see cref="ICacheService"/> are for values that can be computed again, so they answer both as a miss.
/// </remarks>
public interface ICrossServiceKeyProbe
{
    /// <summary>Asks the store for the key.</summary>
    /// <param name="key">A key that starts with <see cref="CrossServiceCacheKeys.Prefix"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether the store holds the key.</returns>
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);
}
