namespace MMCA.Common.Shared.Time;

/// <summary>
/// Normalizes a <see cref="DateTime"/> to <see cref="DateTimeKind.Utc"/> under the one rule the
/// framework stores and transports instants by: a <see cref="DateTimeKind.Utc"/> value is kept, a
/// <see cref="DateTimeKind.Local"/> value is converted, and a <see cref="DateTimeKind.Unspecified"/>
/// value is stamped as UTC rather than converted.
/// </summary>
/// <remarks>
/// Unspecified is read as UTC because every instant the system writes is UTC: a value deserialized
/// from JSON or read back from a database column typically arrives unspecified, and treating it as
/// local would shift it by the host's offset. The result serializes with the UTC marker
/// (<c>Z</c>), which is how a data export or a webhook payload states what clock it is on.
/// </remarks>
public static class UtcDateTimeExtensions
{
    /// <summary>Returns the same instant with <see cref="DateTimeKind.Utc"/>.</summary>
    /// <param name="value">The instant to normalize.</param>
    /// <returns>The value itself when already UTC, the converted value when local, otherwise the value stamped as UTC.</returns>
    public static DateTime AsUtc(this DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

    /// <summary>
    /// Returns the same instant with <see cref="DateTimeKind.Utc"/>, or <see langword="null"/> when
    /// there is no value.
    /// </summary>
    /// <param name="value">The optional instant to normalize.</param>
    /// <returns><see langword="null"/>, or the value normalized as <see cref="AsUtc(DateTime)"/> does.</returns>
    public static DateTime? AsUtc(this DateTime? value) => value?.AsUtc();
}
