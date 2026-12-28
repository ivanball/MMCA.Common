using System.Globalization;
using AwesomeAssertions;
using MMCA.Common.Shared.Time;

namespace MMCA.Common.Shared.Tests.Time;

/// <summary>
/// What a clock on the wall says and when it says it, in zones that differ on purpose: a one-hour
/// change at 02:00 (New York), a change at midnight that skips it (Santiago, Cairo) or repeats it
/// (Havana), a half-hour change (Lord Howe Island), a zone whose own data calls the winter the
/// daylight time (Dublin), and two with no change at all.
/// </summary>
public sealed class WallClockTests
{
    private const string NewYork = "America/New_York";
    private const string Santiago = "America/Santiago";
    private const string Havana = "America/Havana";
    private const string Cairo = "Africa/Cairo";
    private const string LordHowe = "Australia/Lord_Howe";
    private const string Dublin = "Europe/Dublin";
    private const string Tokyo = "Asia/Tokyo";
    private const string Utc = "UTC";

    /// <summary>Zone, a time the clocks skip, what they show instead, and that instant in UTC.</summary>
    public static TheoryData<string, string, string, string> Skipped { get; } = new()
    {
        { NewYork, "2027-03-14T02:00:00", "2027-03-14T03:00:00", "2027-03-14T07:00:00" },
        { NewYork, "2027-03-14T02:30:00", "2027-03-14T03:30:00", "2027-03-14T07:30:00" },
        { Santiago, "2027-09-05T00:00:00", "2027-09-05T01:00:00", "2027-09-05T04:00:00" },
        { Santiago, "2027-09-05T00:30:00", "2027-09-05T01:30:00", "2027-09-05T04:30:00" },
        { Cairo, "2027-04-30T00:00:00", "2027-04-30T01:00:00", "2027-04-29T22:00:00" },
        { LordHowe, "2027-10-03T02:15:00", "2027-10-03T02:45:00", "2027-10-02T15:45:00" },
        { Dublin, "2027-03-28T01:30:00", "2027-03-28T02:30:00", "2027-03-28T01:30:00" },
    };

    /// <summary>Zone, a time the clocks show twice, and the first of the two instants in UTC.</summary>
    public static TheoryData<string, string, string> Repeated { get; } = new()
    {
        { NewYork, "2027-11-07T01:00:00", "2027-11-07T05:00:00" },
        { NewYork, "2027-11-07T01:30:00", "2027-11-07T05:30:00" },
        { Santiago, "2027-04-03T23:30:00", "2027-04-04T02:30:00" },
        { Havana, "2027-11-07T00:00:00", "2027-11-07T04:00:00" },
        { LordHowe, "2027-04-04T01:45:00", "2027-04-03T14:45:00" },
        { Dublin, "2027-10-31T01:30:00", "2027-10-31T00:30:00" },
    };

    /// <summary>Zone, a time the clocks show once, and that instant in UTC.</summary>
    public static TheoryData<string, string, string> Ordinary { get; } = new()
    {
        { NewYork, "2027-01-15T12:00:00", "2027-01-15T17:00:00" },
        { NewYork, "2027-07-15T12:00:00", "2027-07-15T16:00:00" },
        { NewYork, "2027-03-14T01:59:59", "2027-03-14T06:59:59" },
        { NewYork, "2027-03-14T03:00:00", "2027-03-14T07:00:00" },
        { NewYork, "2027-11-07T00:59:59", "2027-11-07T04:59:59" },
        { NewYork, "2027-11-07T02:00:00", "2027-11-07T07:00:00" },
        { Santiago, "2027-09-05T01:00:00", "2027-09-05T04:00:00" },
        { LordHowe, "2027-10-03T02:30:00", "2027-10-02T15:30:00" },
        { LordHowe, "2027-04-04T01:29:00", "2027-04-03T14:29:00" },
        { LordHowe, "2027-04-04T02:00:00", "2027-04-03T15:30:00" },
        { Dublin, "2027-01-15T12:00:00", "2027-01-15T12:00:00" },
        { Dublin, "2027-07-15T12:00:00", "2027-07-15T11:00:00" },
        { Tokyo, "2027-07-15T12:00:00", "2027-07-15T03:00:00" },
        { Utc, "2027-03-14T02:30:00", "2027-03-14T02:30:00" },
        { Utc, "2027-11-07T01:30:00", "2027-11-07T01:30:00" },
    };

    [Theory]
    [MemberData(nameof(Skipped))]
    public void ASkippedTime_DoesNotExist_AndMovesForwardByTheGap(string zoneId, string wallClock, string shownInstead, string utc)
    {
        var zone = Zone(zoneId);

        WallClock.Exists(Time(wallClock), zone).Should().BeFalse();
        WallClock.IsRepeated(Time(wallClock), zone).Should().BeFalse();
        var instant = WallClock.ToInstant(Time(wallClock), zone);

        instant.Should().Be(Instant(utc));
        instant.Offset.Should().Be(TimeSpan.Zero);
        WallClock.AtInstant(instant, zone).Should().Be(Time(shownInstead));
    }

    [Theory]
    [MemberData(nameof(Repeated))]
    public void ARepeatedTime_IsTheFirstOfTheTwo(string zoneId, string wallClock, string utc)
    {
        var zone = Zone(zoneId);

        WallClock.Exists(Time(wallClock), zone).Should().BeTrue();
        WallClock.IsRepeated(Time(wallClock), zone).Should().BeTrue();
        var instant = WallClock.ToInstant(Time(wallClock), zone);

        instant.Should().Be(Instant(utc));
        instant.Offset.Should().Be(TimeSpan.Zero);
        WallClock.AtInstant(instant, zone).Should().Be(Time(wallClock));
    }

    [Theory]
    [MemberData(nameof(Ordinary))]
    public void AnOrdinaryTime_ExistsOnce(string zoneId, string wallClock, string utc)
    {
        var zone = Zone(zoneId);

        WallClock.Exists(Time(wallClock), zone).Should().BeTrue();
        WallClock.IsRepeated(Time(wallClock), zone).Should().BeFalse();
        var instant = WallClock.ToInstant(Time(wallClock), zone);

        instant.Should().Be(Instant(utc));
        instant.Offset.Should().Be(TimeSpan.Zero);
        WallClock.AtInstant(instant, zone).Should().Be(Time(wallClock));
    }

    // Checked against the clock itself: every quarter of an hour of the year is converted to what the
    // clock shows, and the answers must agree with which of those readings turned up, and how often.
    [Theory]
    [InlineData(NewYork)]
    [InlineData(Santiago)]
    [InlineData(Havana)]
    [InlineData(Cairo)]
    [InlineData(LordHowe)]
    [InlineData(Dublin)]
    [InlineData(Tokyo)]
    [InlineData(Utc)]
    public void ThroughAWholeYear_TheAnswersAgreeWithWhatTheClockShows(string zoneId)
    {
        var zone = Zone(zoneId);
        var step = TimeSpan.FromMinutes(15);
        Dictionary<DateTime, List<DateTimeOffset>> shown = [];
        for (var instant = Instant("2026-12-30T00:00:00"); instant < Instant("2028-01-03T00:00:00"); instant += step)
        {
            var reading = TimeZoneInfo.ConvertTime(instant, zone).DateTime;
            if (!shown.TryGetValue(reading, out var instants))
            {
                shown[reading] = instants = [];
            }

            instants.Add(instant);
        }

        List<string> wrong = [];
        for (var wallClock = Time("2027-01-01T00:00:00"); wallClock < Time("2028-01-01T00:00:00"); wallClock += step)
        {
            var instants = shown.GetValueOrDefault(wallClock, []);
            var converted = WallClock.ToInstant(wallClock, zone);
            if (WallClock.Exists(wallClock, zone) != instants.Count > 0
                || WallClock.IsRepeated(wallClock, zone) != instants.Count > 1
                || instants.Count > 0 && converted != instants[0]
                || instants.Count == 0 && WallClock.AtInstant(converted, zone) <= wallClock)
            {
                wrong.Add(wallClock.ToString("s", CultureInfo.InvariantCulture));
            }
        }

        wrong.Should().BeEmpty();
    }

    // A country can move its standard time with no daylight saving involved. The clocks jump all the
    // same: here from 00:00 to 01:00 on 1 July 2027, and in the other zone from 00:00 back to 23:00.
    [Fact]
    public void AStandardTimeThatMovesForward_SkipsTheTimesBetween()
    {
        // North Korea went from +08:30 to +09:00 on 4 May 2018 at 23:30.
        var zone = Zone("Asia/Pyongyang");

        WallClock.Exists(Time("2018-05-04T23:15:00"), zone).Should().BeTrue();
        WallClock.Exists(Time("2018-05-04T23:45:00"), zone).Should().BeFalse();
        WallClock.ToInstant(Time("2018-05-04T23:45:00"), zone).Should().Be(Instant("2018-05-04T15:15:00"));
        WallClock.StartOfDay(new DateOnly(2018, 5, 5), zone).Should().Be(Instant("2018-05-04T15:00:00"));
    }

    [Fact]
    public void AStandardTimeThatMovesBack_RepeatsTheTimesBefore()
    {
        // South Sudan went from +03:00 to +02:00 on 1 February 2021 at 00:00.
        var zone = Zone("Africa/Juba");

        WallClock.IsRepeated(Time("2021-01-31T23:30:00"), zone).Should().BeTrue();
        WallClock.ToInstant(Time("2021-01-31T23:30:00"), zone).Should().Be(Instant("2021-01-31T20:30:00"));
        WallClock.IsRepeated(Time("2021-02-01T00:30:00"), zone).Should().BeFalse();
        WallClock.StartOfDay(new DateOnly(2021, 2, 1), zone).Should().Be(Instant("2021-01-31T22:00:00"));
    }

    [Theory]
    [InlineData("2027-03-14T02:30:00")]
    [InlineData("2027-11-07T01:30:00")]
    [InlineData("2027-07-15T12:00:00")]
    public void TheKindOfADateTime_IsIgnored(string wallClock)
    {
        var zone = Zone(NewYork);
        var unspecified = Time(wallClock);

        foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Local })
        {
            var other = DateTime.SpecifyKind(unspecified, kind);

            WallClock.Exists(other, zone).Should().Be(WallClock.Exists(unspecified, zone));
            WallClock.IsRepeated(other, zone).Should().Be(WallClock.IsRepeated(unspecified, zone));
            WallClock.ToInstant(other, zone).Should().Be(WallClock.ToInstant(unspecified, zone));
        }
    }

    [Theory]
    [InlineData(NewYork)]
    [InlineData(Tokyo)]
    [InlineData(LordHowe)]
    [InlineData(Dublin)]
    [InlineData(Utc)]
    public void ToInstant_NeverThrowsAtTheEndsOfTheCalendar(string zoneId)
    {
        var zone = Zone(zoneId);

        foreach (var wallClock in new[]
        {
            DateTime.MinValue, DateTime.MinValue.AddMinutes(30), DateTime.MaxValue.AddMinutes(-30), DateTime.MaxValue,
        })
        {
            var act = () => WallClock.ToInstant(wallClock, zone);

            act.Should().NotThrow().Which.Offset.Should().Be(TimeSpan.Zero);
        }
    }

    [Fact]
    public void ToInstant_BeyondTheCalendar_IsItsFirstOrLastInstant()
    {
        WallClock.ToInstant(DateTime.MinValue, Zone(Tokyo)).Should().Be(DateTimeOffset.MinValue);
        WallClock.ToInstant(DateTime.MinValue.AddHours(1), Zone(Tokyo)).Should().Be(DateTimeOffset.MinValue);
        WallClock.StartOfDay(DateOnly.MinValue, Zone(Tokyo)).Should().Be(DateTimeOffset.MinValue);
        WallClock.ToInstant(DateTime.MaxValue, Zone(NewYork)).Should().Be(DateTimeOffset.MaxValue);
        WallClock.ToInstant(DateTime.MaxValue.AddHours(-1), Zone(NewYork)).Should().Be(DateTimeOffset.MaxValue);
        WallClock.StartOfDay(DateOnly.MaxValue, Zone(NewYork)).Should().Be(Instant("9999-12-31T05:00:00"));
    }

    [Theory]
    [InlineData(NewYork, "2027-03-14", "2027-03-14T05:00:00")]
    [InlineData(NewYork, "2027-07-15", "2027-07-15T04:00:00")]
    [InlineData(Santiago, "2027-09-05", "2027-09-05T04:00:00")]
    [InlineData(Cairo, "2027-04-30", "2027-04-29T22:00:00")]
    [InlineData(Havana, "2027-11-07", "2027-11-07T04:00:00")]
    [InlineData(Tokyo, "2027-07-15", "2027-07-14T15:00:00")]
    [InlineData(Utc, "2027-07-15", "2027-07-15T00:00:00")]
    public void StartOfDay_IsTheFirstMomentTheClockShowsThatDay(string zoneId, string day, string utc)
    {
        var zone = Zone(zoneId);
        var date = DateOnly.Parse(day, CultureInfo.InvariantCulture);

        var start = WallClock.StartOfDay(date, zone);

        start.Should().Be(Instant(utc));
        start.Offset.Should().Be(TimeSpan.Zero);
        WallClock.DayAt(start, zone).Should().Be(date);
        WallClock.DayAt(start.AddSeconds(-1), zone).Should().Be(date.AddDays(-1));
    }

    [Fact]
    public void AtInstant_IsWhatTheClockShows_WhateverTheOffsetOfTheInstant()
    {
        var zone = Zone(NewYork);
        var instant = Instant("2027-07-15T16:00:00");

        var shown = WallClock.AtInstant(instant, zone);

        shown.Should().Be(Time("2027-07-15T12:00:00"));
        shown.Kind.Should().Be(DateTimeKind.Unspecified);
        WallClock.AtInstant(instant.ToOffset(TimeSpan.FromHours(9)), zone).Should().Be(shown);
        WallClock.AtInstant(instant, TimeZoneInfo.Utc).Kind.Should().Be(DateTimeKind.Unspecified);
    }

    [Theory]
    [InlineData(NewYork, "2027-01-01T04:59:59", "2026-12-31")]
    [InlineData(NewYork, "2027-01-01T05:00:00", "2027-01-01")]
    [InlineData(Tokyo, "2026-12-31T15:00:00", "2027-01-01")]
    [InlineData(Utc, "2026-12-31T23:59:59", "2026-12-31")]
    public void DayAt_IsTheDayOnThatClock(string zoneId, string utc, string expected)
    {
        var day = DateOnly.Parse(expected, CultureInfo.InvariantCulture);

        WallClock.DayAt(Instant(utc), Zone(zoneId)).Should().Be(day);
        WallClock.DayAt(Instant(utc).ToOffset(TimeSpan.FromHours(-11)), Zone(zoneId)).Should().Be(day);
    }

    [Fact]
    public void WithNoZone_EveryMemberRefuses()
    {
        Action[] calls =
        [
            () => WallClock.Exists(default, null!),
            () => WallClock.IsRepeated(default, null!),
            () => WallClock.ToInstant(default, null!),
            () => WallClock.StartOfDay(default, null!),
            () => WallClock.AtInstant(default, null!),
            () => WallClock.DayAt(default, null!),
        ];

        foreach (var call in calls)
        {
            call.Should().Throw<ArgumentNullException>();
        }
    }

    private static TimeZoneInfo Zone(string id) => TimeZoneInfo.FindSystemTimeZoneById(id);

    private static DateTime Time(string text) =>
        DateTime.ParseExact(text, "s", CultureInfo.InvariantCulture, DateTimeStyles.None);

    private static DateTimeOffset Instant(string utc) =>
        new(DateTime.SpecifyKind(Time(utc), DateTimeKind.Utc));
}
