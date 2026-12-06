using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Shared.ValueObjects.Financial;

/// <summary>
/// Immutable value object representing a monetary amount paired with a <see cref="Financial.Currency"/>.
/// Arithmetic operations enforce currency compatibility — adding two different currencies produces a
/// <see cref="CurrencyMismatch"/> error. The <see cref="Currency.None"/> sentinel acts as an identity
/// element for addition, allowing <see cref="Zero()"/> to be used as an accumulator seed regardless
/// of the target currency.
/// </summary>
/// <remarks>
/// Configured as an EF owned type via <c>OwnsOne</c> in entity configurations; prefer the shipped
/// <c>MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeBuilderExtensions.OwnsMoney</c>
/// helper, which produces that mapping (amount column plus ISO 4217 code column) together with the
/// currency round-trip fallback every hand-rolled block has to repeat.
/// </remarks>
[DataContract]
public sealed record Money : ValueObject, IJsonOnDeserialized
{
    /// <summary>Validation error returned when <see cref="Create"/> is called with <see cref="Currency.None"/>.</summary>
    public static readonly Error NoCurrency = Error.Validation("Money.NoCurrency", "Currency is required.");

    /// <summary>Validation error returned when an arithmetic operation combines two different real currencies.</summary>
    public static readonly Error CurrencyMismatch = Error.Validation("Money.CurrencyMismatch", "Currencies have to be equal.");

    /// <summary>
    /// Validation error returned when <see cref="Create"/> is called with an amount carrying more
    /// decimal places than <see cref="Financial.Currency.MinorUnits"/> allows.
    /// </summary>
    public static readonly Error ExcessScale = Error.Validation("Money.ExcessScale", "The amount has more decimal places than the currency allows.");

    /// <summary>Gets the monetary amount. May be negative (e.g. for refunds or adjustments).</summary>
    [DataMember(Order = 1)]
    public decimal Amount { get; init; }

    /// <summary>Gets the currency for this monetary value.</summary>
    [DataMember(Order = 2)]
    public Currency Currency { get; init; }

    /// <summary>Gets a value indicating whether the amount is less than zero.</summary>
    public bool IsNegative => Amount < 0;

    /// <summary>
    /// Round-trip constructor: used by System.Text.Json and by EF Core when it materializes the
    /// owned type. Every round-trip must supply a currency, because "no currency" is represented by
    /// the <see cref="Financial.Currency.None"/> sentinel and never by <see langword="null"/>.
    /// A missing currency (a JSON payload omitting the currency property or carrying a JSON
    /// <see langword="null"/>) is refused as a <see cref="JsonException"/>, so the MVC body formatter
    /// answers 400 with the JSON path instead of a 500. An EF value converter that yields
    /// <see langword="null"/> is a broken contract and fails fast with the same exception: a null
    /// currency never becomes a value. <see cref="Create"/> keeps <see cref="ArgumentNullException"/>
    /// for non-JSON callers.
    /// </summary>
    /// <param name="amount">The monetary amount.</param>
    /// <param name="currency">The currency; <see cref="Financial.Currency.None"/> for a currency-less zero.</param>
    /// <exception cref="JsonException">Thrown when <paramref name="currency"/> is <see langword="null"/>.</exception>
    [JsonConstructor]
    private Money(decimal amount, Currency currency)
    {
        if (currency is null)
        {
            throw new JsonException("Money requires a currency.");
        }

        Amount = amount;
        Currency = currency;
    }

    /// <summary>
    /// JSON-only guard on the round-trip constructor, which bypasses <see cref="Create"/>. The JSON
    /// currency converter reads the empty code back as <see cref="Financial.Currency.None"/> so a
    /// serialized <see cref="Zero()"/> round-trips, but only a ZERO amount may carry that sentinel:
    /// a non-zero amount with no currency is refused as invalid JSON (a 400 on the MVC path) instead
    /// of becoming a value whose amount the arithmetic silently drops. EF materialization does not
    /// run this callback, so a stored row is never refused here.
    /// </summary>
    /// <exception cref="JsonException">The payload carries a non-zero amount without a currency.</exception>
    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Currency == Currency.None && Amount != 0)
        {
            throw new JsonException("A non-zero amount requires a currency.");
        }
    }

    /// <summary>
    /// Creates a <see cref="Money"/> instance with the specified amount and currency.
    /// Rejects <see cref="Currency.None"/> since external callers must always specify a real currency,
    /// and rejects an amount whose VALUE needs more decimal places than the currency's
    /// <see cref="Financial.Currency.MinorUnits"/>, so the in-memory value equals what the
    /// <c>decimal(18,2)</c> column stores. Trailing zeros do not count: 10.500 USD is accepted
    /// (it equals 10.50), 10.005 USD is refused.
    /// </summary>
    /// <param name="amount">The monetary amount.</param>
    /// <param name="currency">The currency (must not be <see cref="Currency.None"/>).</param>
    /// <returns>
    /// A success result with the money value, or a validation error if the currency is missing
    /// (<see cref="NoCurrency"/>) or the amount carries excess decimal places (<see cref="ExcessScale"/>).
    /// </returns>
    public static Result<Money> Create(decimal amount, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(currency);

        if (currency == Currency.None)
            return Result.Failure<Money>(NoCurrency);

        if (!FitsScale(amount, currency.MinorUnits))
        {
            return Result.Failure<Money>(ExcessScale
                .WithSource(nameof(Create))
                .WithTarget(currency.Code));
        }

        return Result.Success(new Money(amount, currency));
    }

    /// <summary>
    /// Determines whether <paramref name="amount"/> needs no more decimal places than
    /// <paramref name="minorUnits"/>: the scale rule <see cref="Create"/> applies, for a caller that
    /// holds a bare amount and a minor-unit count rather than a <see cref="Money"/> (a configured
    /// threshold, a validator over a request field). Trailing zeros do not count: 10.500 fits two
    /// minor units (it equals 10.50), 10.005 does not.
    /// </summary>
    /// <param name="amount">The amount to check.</param>
    /// <param name="minorUnits">The allowed number of decimal places, from 0 to 28 (e.g. <see cref="Financial.Currency.MinorUnits"/>).</param>
    /// <returns><see langword="true"/> when the amount carries no excess decimal places.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minorUnits"/> is less than 0 or greater than 28.</exception>
    public static bool FitsScale(decimal amount, int minorUnits) =>
        amount == Math.Round(amount, minorUnits, MidpointRounding.ToZero);

    /// <summary>
    /// Determines whether this amount needs no more decimal places than its currency's
    /// <see cref="Financial.Currency.MinorUnits"/>, the rule <see cref="Create"/> enforces. A value
    /// built by <see cref="Create"/> always fits; one deserialized from JSON may not, because the
    /// round-trip constructor does not check scale. A method rather than a property on purpose: a property
    /// would be serialized with every <see cref="Money"/> and change the API's response shape.
    /// </summary>
    /// <returns><see langword="true"/> when the amount carries no excess decimal places.</returns>
    public bool FitsCurrencyScale() => FitsScale(Amount, Currency.MinorUnits);

    /// <summary>
    /// Adds two money values. Throws <see cref="InvalidOperationException"/> on currency mismatch.
    /// Prefer <see cref="Add"/> for Result-based error handling.
    /// </summary>
    /// <param name="first">The left operand.</param>
    /// <param name="second">The right operand.</param>
    /// <returns>A new <see cref="Money"/> with the summed amount.</returns>
    public static Money operator +(Money first, Money second)
    {
        var result = Add(first, second);
        return result.TryGetValue(out var sum)
            ? sum
            : throw new InvalidOperationException(result.Errors[0].Message);
    }

    /// <summary>Multiplies the monetary amount by a quantity.</summary>
    /// <param name="first">The money value.</param>
    /// <param name="quantity">The multiplier.</param>
    /// <returns>A new <see cref="Money"/> with the multiplied amount.</returns>
    public static Money operator *(Money first, int quantity)
        => new(first.Amount * quantity, first.Currency);

    /// <summary>
    /// Safely adds two money values with Result-based error handling.
    /// Returns a <see cref="CurrencyMismatch"/> error if currencies differ
    /// (unless one side is <see cref="Currency.None"/>).
    /// </summary>
    /// <param name="first">The first money value.</param>
    /// <param name="second">The second money value.</param>
    /// <returns>A success result with the sum, or a failure with <see cref="CurrencyMismatch"/>.</returns>
    public static Result<Money> Add(Money first, Money second)
    {
        if (first.Currency != Currency.None && second.Currency != Currency.None
            && first.Currency != second.Currency)
        {
            return Result.Failure<Money>(CurrencyMismatch
                .WithSource(nameof(Add))
                .WithTarget($"{first.Currency.Code} + {second.Currency.Code}"));
        }

        return Result.Success(AddUnchecked(first, second));
    }

    /// <summary>Multiplies the monetary amount by a quantity. Equivalent to the <c>*</c> operator.</summary>
    /// <param name="first">The money value.</param>
    /// <param name="quantity">The multiplier.</param>
    /// <returns>A new <see cref="Money"/> with the multiplied amount.</returns>
    public static Money Multiply(Money first, int quantity) => first * quantity;

    /// <summary>
    /// Adds two money values without currency validation.
    /// Treats <see cref="Currency.None"/> as an identity element — if one side has no currency,
    /// the other side's currency is preserved.
    /// </summary>
    private static Money AddUnchecked(Money first, Money second)
    {
        if (first.Currency == Currency.None)
            return second;
        if (second.Currency == Currency.None)
            return first;
        return new(first.Amount + second.Amount, first.Currency);
    }

    /// <summary>Creates a zero-amount money with <see cref="Currency.None"/>. Useful as an accumulator seed.</summary>
    /// <returns>A zero <see cref="Money"/> with no currency.</returns>
    public static Money Zero() => new(0, Currency.None);

    /// <summary>Creates a zero-amount money with the specified currency.</summary>
    /// <param name="currency">The currency for the zero value.</param>
    /// <returns>A zero <see cref="Money"/> in the given currency.</returns>
    public static Money Zero(Currency currency) => new(0, currency);

    /// <summary>
    /// Creates a <see cref="Money"/> without currency validation, for callers inside this assembly
    /// only (no <c>InternalsVisibleTo</c> exposes it).
    /// </summary>
    internal static Money CreateUnsafe(decimal amount, Currency currency) => new(amount, currency);

    /// <summary>Determines whether this money value is zero in its currency.</summary>
    /// <returns><see langword="true"/> if the amount equals zero for this currency.</returns>
    public bool IsZero() => this == Zero(Currency);
}
