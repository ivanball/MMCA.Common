namespace MMCA.Common.Shared.Time;

/// <summary>
/// Goes between the time a clock on the wall shows in a time zone and the instant that is, under one
/// rule for the two moments of the year when that is not one to one: a time the clocks show twice (the
/// hour repeated when daylight saving ends) means the FIRST of the two, and a time they never show (the
/// hour skipped when it begins) moves forward by the length of the gap.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why not <see cref="TimeZoneInfo.ConvertTimeToUtc(DateTime, TimeZoneInfo)"/>.</b> It takes the
/// SECOND of a repeated time and throws for a skipped one, and midnight itself is skipped in some zones
/// (Santiago, Cairo), so a plain "start of the day" throws there once a year.
/// </para>
/// <para>
/// A form that lets a person type a time should ask <see cref="Exists"/> and say so when the answer is
/// no, instead of saving a moved time without a word.
/// </para>
/// <para>
/// The <see cref="DateTime.Kind"/> of an argument is ignored: the value is read as what the clock shows.
/// Results that are instants have offset zero, the form PostgreSQL's <c>timestamptz</c> accepts.
/// </para>
/// </remarks>
public static class WallClock
{
    /// <summary>Whether the clocks of the zone ever show this time.</summary>
    /// <param name="wallClock">The time on the clock.</param>
    /// <param name="zone">The time zone.</param>
    /// <returns><see langword="false"/> for a time skipped when the clocks go forward.</returns>
    public static bool Exists(DateTime wallClock, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);

        var (before, after) = OffsetsAround(wallClock, zone);
        return IsShown(wallClock, before, zone) || IsShown(wallClock, after, zone);
    }

    /// <summary>Whether the clocks of the zone show this time twice.</summary>
    /// <param name="wallClock">The time on the clock.</param>
    /// <param name="zone">The time zone.</param>
    /// <returns><see langword="true"/> for a time repeated when the clocks go back.</returns>
    public static bool IsRepeated(DateTime wallClock, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);

        var (before, after) = OffsetsAround(wallClock, zone);
        return before != after && IsShown(wallClock, before, zone) && IsShown(wallClock, after, zone);
    }

    /// <summary>
    /// The instant at which a clock of the zone shows this time: the first of the two for a repeated
    /// time, and for a skipped one the time moved forward by the length of the gap.
    /// </summary>
    /// <param name="wallClock">The time on the clock.</param>
    /// <param name="zone">The time zone.</param>
    /// <returns>The instant, with offset zero. Clamped at the two ends of the calendar.</returns>
    public static DateTimeOffset ToInstant(DateTime wallClock, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);

        // The offset in force before a change gives the first of a repeated time, and it is also the one
        // that carries a skipped time across the gap; the later offset applies only when the change is
        // already behind the time asked for.
        var (before, after) = OffsetsAround(wallClock, zone);
        var offset = !IsShown(wallClock, before, zone) && IsShown(wallClock, after, zone) ? after : before;
        return InstantAt(wallClock, offset);
    }

    /// <summary>
    /// The instant a day begins in the zone. Where the clocks skip midnight, that is the moment they
    /// jump, not an error.
    /// </summary>
    /// <param name="day">The calendar day.</param>
    /// <param name="zone">The time zone.</param>
    /// <returns>The instant, with offset zero.</returns>
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone) =>
        ToInstant(day.ToDateTime(TimeOnly.MinValue), zone);

    /// <summary>What a clock of the zone shows at an instant.</summary>
    /// <param name="instant">The instant.</param>
    /// <param name="zone">The time zone.</param>
    /// <returns>The time on the clock, with <see cref="DateTimeKind.Unspecified"/>.</returns>
    public static DateTime AtInstant(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);

        return TimeZoneInfo.ConvertTime(instant, zone).DateTime;
    }

    /// <summary>The calendar day it is in the zone at an instant.</summary>
    /// <param name="instant">The instant.</param>
    /// <param name="zone">The time zone.</param>
    /// <returns>The day.</returns>
    public static DateOnly DayAt(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(AtInstant(instant, zone));

    // One day to either side is more than any offset, so each side is read clear of a change at the time
    // itself, and no zone changes its clocks twice in two days. Asking the zone about INSTANTS is what
    // makes this hold for every kind of change (daylight saving that is a negative offset, a whole day
    // left out), where the zone's own questions about local times follow its rule data.
    private static (TimeSpan Before, TimeSpan After) OffsetsAround(DateTime wallClock, TimeZoneInfo zone) =>
        (zone.GetUtcOffset(Clamped(wallClock.Ticks - TimeSpan.TicksPerDay)),
            zone.GetUtcOffset(Clamped(wallClock.Ticks + TimeSpan.TicksPerDay)));

    private static bool IsShown(DateTime wallClock, TimeSpan offset, TimeZoneInfo zone) =>
        zone.GetUtcOffset(InstantAt(wallClock, offset)) == offset;

    private static DateTimeOffset InstantAt(DateTime wallClock, TimeSpan offset) =>
        Clamped(wallClock.Ticks - offset.Ticks);

    private static DateTimeOffset Clamped(long ticks) =>
        new(Math.Clamp(ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks), TimeSpan.Zero);
}
