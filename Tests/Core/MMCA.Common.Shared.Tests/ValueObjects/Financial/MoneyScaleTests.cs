using System.Globalization;
using System.Text.Json;
using AwesomeAssertions;
using MMCA.Common.Shared.ValueObjects.Financial;

namespace MMCA.Common.Shared.Tests.ValueObjects.Financial;

/// <summary>
/// The public currency-scale rule: the static form for a caller holding a bare amount, the instance
/// form for a <see cref="Money"/>, and the guarantee that it stays a method so it never joins the
/// serialized shape.
/// </summary>
public sealed class MoneyScaleTests
{
    [Theory]
    [InlineData("10", 2, true)]
    [InlineData("10.5", 2, true)]
    [InlineData("10.50", 2, true)]
    [InlineData("10.500", 2, true)]
    [InlineData("10.005", 2, false)]
    [InlineData("-0.001", 2, false)]
    [InlineData("10.5", 0, false)]
    [InlineData("10", 0, true)]
    [InlineData("0.0001", 4, true)]
    public void FitsScale_MatchesTheRuleCreateEnforces(string amount, int minorUnits, bool expected)
    {
        var value = decimal.Parse(amount, CultureInfo.InvariantCulture);

        Money.FitsScale(value, minorUnits).Should().Be(expected);
    }

    [Theory]
    [InlineData("10.50")]
    [InlineData("10.005")]
    [InlineData("-3.141")]
    public void FitsScale_AgreesWithCreate(string amount)
    {
        var value = decimal.Parse(amount, CultureInfo.InvariantCulture);

        Money.FitsScale(value, Currency.Usd.MinorUnits).Should().Be(Money.Create(value, Currency.Usd).IsSuccess);
    }

    [Fact]
    public void FitsScale_WithMinorUnitsOutOfRange_Throws()
    {
        var act = () => Money.FitsScale(1m, -1);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void FitsCurrencyScale_ForACreatedValue_IsTrue() =>
        Money.Create(10.5m, Currency.Usd).Value!.FitsCurrencyScale().Should().BeTrue();

    [Fact]
    public void FitsCurrencyScale_ForADeserializedValueWithExcessScale_IsFalse()
    {
        // The JSON round-trip constructor does not check scale, which is exactly the value the
        // instance form exists to catch.
        var json = JsonSerializer.Serialize(Money.Create(12.5m, Currency.Usd).Value!)
            .Replace("12.5", "10.005", StringComparison.Ordinal);
        var money = JsonSerializer.Deserialize<Money>(json)!;

        money.Amount.Should().Be(10.005m);

        money.FitsCurrencyScale().Should().BeFalse();
    }

    [Fact]
    public void Serialization_DoesNotIncludeTheScaleCheck()
    {
        var json = JsonSerializer.Serialize(Money.Create(10.5m, Currency.Usd).Value!);

        json.Should().NotContain("Fits", "a property would change every consumer's OpenAPI shape; the check is a method");
    }
}
