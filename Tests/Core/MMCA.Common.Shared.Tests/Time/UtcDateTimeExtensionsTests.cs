using System.Text.Json;
using AwesomeAssertions;
using MMCA.Common.Shared.Time;

namespace MMCA.Common.Shared.Tests.Time;

/// <summary>
/// The one UTC normalization rule: UTC kept, Local converted, Unspecified stamped (never shifted),
/// with a nullable form that passes null through.
/// </summary>
public sealed class UtcDateTimeExtensionsTests
{
    private static readonly DateTime Instant = new(2026, 12, 5, 14, 30, 15, DateTimeKind.Utc);

    [Fact]
    public void AsUtc_Utc_IsReturnedUnchanged()
    {
        var result = Instant.AsUtc();

        result.Should().Be(Instant);
        result.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void AsUtc_Unspecified_IsStampedNotShifted()
    {
        var unspecified = DateTime.SpecifyKind(Instant, DateTimeKind.Unspecified);

        var result = unspecified.AsUtc();

        result.Kind.Should().Be(DateTimeKind.Utc);
        result.Ticks.Should().Be(Instant.Ticks, "the system stores UTC, so an unspecified value is already on the UTC clock");
    }

    [Fact]
    public void AsUtc_Local_IsConverted()
    {
        var local = Instant.ToLocalTime();

        var result = local.AsUtc();

        result.Kind.Should().Be(DateTimeKind.Utc);
        result.Should().Be(Instant);
    }

    [Fact]
    public void AsUtc_Nullable_PassesNullThrough() =>
        ((DateTime?)null).AsUtc().Should().BeNull();

    [Fact]
    public void AsUtc_Nullable_WithValue_NormalizesIt()
    {
        DateTime? unspecified = DateTime.SpecifyKind(Instant, DateTimeKind.Unspecified);

        var result = unspecified.AsUtc();

        result.Should().NotBeNull();
        result!.Value.Kind.Should().Be(DateTimeKind.Utc);
        result.Value.Ticks.Should().Be(Instant.Ticks);
    }

    [Fact]
    public void AsUtc_Result_SerializesWithTheUtcMarker()
    {
        var unspecified = DateTime.SpecifyKind(Instant, DateTimeKind.Unspecified);

        JsonSerializer.Serialize(unspecified).Should().NotEndWith("Z\"", "an unspecified value carries no zone marker");
        JsonSerializer.Serialize(unspecified.AsUtc()).Should().Be("\"2026-12-05T14:30:15Z\"");
    }
}
