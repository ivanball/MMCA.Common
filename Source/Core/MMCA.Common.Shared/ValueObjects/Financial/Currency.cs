using System.Text.Json;
using System.Text.Json.Serialization;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Shared.ValueObjects.Financial;

/// <summary>
/// Value object representing an ISO 4217 currency. Uses a closed set of supported currencies
/// (<see cref="All"/>) and a private constructor to prevent arbitrary instances.
/// <see cref="None"/> is an internal sentinel used by <see cref="Money.Zero()"/> to represent
/// "no currency yet". It crosses the wire only as the empty code of a zero amount:
/// <see cref="CurrencyJsonConverter"/> reads that empty code back as the sentinel, so a zero total round-trips, and
/// <see cref="Money"/>'s JSON read refuses the sentinel beside a non-zero amount.
/// </summary>
[JsonConverter(typeof(CurrencyJsonConverter))]
public sealed record Currency : ValueObject
{
    /// <summary>Validation error returned when a currency code is null or empty.</summary>
    public static readonly Error EmptyCurrency = Error.Validation("Currency.Empty", "Currency code cannot be empty.");

    /// <summary>Validation error returned when a currency code is not in <see cref="All"/>.</summary>
    public static readonly Error InvalidCurrency = Error.Validation("Currency.Invalid", "Invalid currency code.");

    /// <summary>Sentinel value representing the absence of a currency. Used internally by <see cref="Money"/>.</summary>
    internal static readonly Currency None = new(string.Empty, minorUnits: 2);

    /// <summary>United States Dollar.</summary>
    public static readonly Currency Usd = new("USD", minorUnits: 2);

    /// <summary>Euro.</summary>
    public static readonly Currency Eur = new("EUR", minorUnits: 2);

    private Currency(string code, int minorUnits)
    {
        Code = code;
        MinorUnits = minorUnits;
    }

    /// <summary>Gets the ISO 4217 three-letter currency code.</summary>
    public string Code { get; init; }

    /// <summary>
    /// Gets the ISO 4217 minor units of the currency: the number of decimal places an amount in this
    /// currency may carry (2 for USD and EUR). <see cref="Money.Create"/> refuses an amount with more.
    /// </summary>
    public int MinorUnits { get; }

    /// <summary>
    /// Resolves a currency from its ISO 4217 code. Only codes present in <see cref="All"/> are accepted.
    /// </summary>
    /// <param name="code">The three-letter currency code (e.g. "USD").</param>
    /// <returns>The matching <see cref="Currency"/> on success, or a validation error on failure.</returns>
    public static Result<Currency> FromCode(string code)
    {
        if (string.IsNullOrEmpty(code))
            return Result.Failure<Currency>([EmptyCurrency]);

        Currency? currency = All.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase));
        if (currency is null)
            return Result.Failure<Currency>([InvalidCurrency]);

        return Result.Success(currency);
    }

    /// <summary>Gets all supported currencies in the system.</summary>
    public static readonly IReadOnlyCollection<Currency> All =
    [
        Usd,
        Eur
    ];
}

/// <summary>
/// Serializes <see cref="Currency"/> as its ISO 4217 code string in JSON.
/// Deserialization validates the code against <see cref="Currency.All"/>; a non-string token
/// (number, object, array, boolean) and an unknown code both throw <see cref="JsonException"/>,
/// and the same converter serves MVC model binding and the non-MVC paths (cache, outbox,
/// integration events, typed HttpClient calls), so they all fail the same way.
/// </summary>
/// <remarks>
/// <see cref="JsonConverter{T}.HandleNull"/> is left at its default (<see langword="false"/>),
/// so the serializer short-circuits a JSON null token before this converter runs and nullable
/// <c>Currency?</c> / <c>Money?</c> members keep deserializing to <see langword="null"/>.
/// </remarks>
public sealed class CurrencyJsonConverter : JsonConverter<Currency>
{
    /// <inheritdoc />
    public override Currency? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("Currency must be a string.");

        string code = reader.GetString() ?? string.Empty;

        // Symmetric with Write: the zero sentinel serializes as the empty code. A non-zero amount
        // with it is refused by Money's JSON read (IJsonOnDeserialized), not here: this converter
        // sees only the currency.
        if (code.Length == 0)
            return Currency.None;

        var result = Currency.FromCode(code);
        if (result.IsFailure)
            throw new JsonException($"Invalid currency code '{code}'.");

        return result.Value;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Currency value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Code);
}
