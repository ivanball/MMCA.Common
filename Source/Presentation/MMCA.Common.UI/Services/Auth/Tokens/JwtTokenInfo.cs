using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;

namespace MMCA.Common.UI.Services.Auth.Tokens;

/// <summary>
/// Lightweight client-side JWT inspection used by token storage to decide when an in-memory access token
/// must be re-acquired, and whether the token that replaced it says something else about the user. No
/// signature validation: the API validates every request.
/// </summary>
/// <remarks>
/// <see cref="IsFresh"/> runs on every outgoing request (on Blazor Server, on the server's CPU), so it
/// reads only the <c>exp</c> claim straight from the payload segment: no token handler is allocated and the token is
/// decoded once.
/// </remarks>
public static class JwtTokenInfo
{
    /// <summary>
    /// The margin every token storage and every direct bearer reader applies before an access token's
    /// expiry: a token closer to expiry than this is treated as stale and re-acquired first. One value, so
    /// the storages and the preference calls that read the bearer themselves can never disagree.
    /// </summary>
    public static readonly TimeSpan DefaultExpirySkew = TimeSpan.FromSeconds(30);

    /// <summary>The largest token read, matching the token handler's default size limit (250 KB).</summary>
    private const int MaximumTokenLength = 250 * 1024;

    /// <summary>Payloads up to this size are decoded on the stack.</summary>
    private const int StackDecodeLimit = 1024;

    /// <summary>The number of dot-separated segments of a compact JWS (header, payload, signature).</summary>
    private const int JwsSegmentCount = 3;

    /// <summary>
    /// The claims that describe the token, not the user: every renewal changes them (<c>sid</c>
    /// included, since a rotation opens a new session row).
    /// </summary>
    private static readonly string[] TokenOwnClaims =
    [
        JwtRegisteredClaimNames.Exp,
        JwtRegisteredClaimNames.Iat,
        JwtRegisteredClaimNames.Nbf,
        JwtRegisteredClaimNames.Jti,
        JwtRegisteredClaimNames.Sid,
    ];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="token"/> is a readable JWT whose expiry is at
    /// least <paramref name="skew"/> in the future. A null, blank, unreadable, (near-)expired token, or one
    /// without an <c>exp</c> claim returns <see langword="false"/> so callers refresh proactively before the
    /// token actually expires.
    /// </summary>
    /// <param name="token">The compact JWT.</param>
    /// <param name="skew">The margin before the expiry at which the token already counts as stale.</param>
    /// <param name="timeProvider">The clock the expiry is compared against.</param>
    /// <returns><see langword="true"/> when the token is fresh.</returns>
    public static bool IsFresh(string? token, TimeSpan skew, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        return !string.IsNullOrWhiteSpace(token)
            && TryReadExpiry(token, out var expiresAt)
            && expiresAt > timeProvider.GetUtcNow().UtcDateTime + skew;
    }

    /// <summary>
    /// Whether <paramref name="renewed"/> carries other claims about the user than
    /// <paramref name="previous"/>, ignoring the order of the claims and the values every renewal
    /// changes. <see langword="false"/> when there is no previous token, or when either one is not a
    /// readable JWT: then there is nothing to compare.
    /// </summary>
    /// <param name="previous">The token whose claims are shown now, when there is one.</param>
    /// <param name="renewed">The token that replaces it.</param>
    /// <returns><see langword="true"/> when the claims about the user differ.</returns>
    internal static bool UserClaimsDiffer(string? previous, string renewed)
    {
        if (string.IsNullOrWhiteSpace(previous) || string.Equals(previous, renewed, StringComparison.Ordinal))
        {
            return false;
        }

        var handler = new JwtSecurityTokenHandler();
        try
        {
            return handler.CanReadToken(previous)
                && handler.CanReadToken(renewed)
                && !ReadUserClaims(handler, previous).SequenceEqual(ReadUserClaims(handler, renewed));
        }
        catch (ArgumentException)
        {
            // Shaped like a JWT with a payload that is not one: a refresh never fails over it.
            return false;
        }
    }

    /// <summary>The token's claims about the user, in one order.</summary>
    private static IEnumerable<(string Type, string Value)> ReadUserClaims(JwtSecurityTokenHandler handler, string token) =>
        handler.ReadJwtToken(token).Claims
            .Where(c => !TokenOwnClaims.Contains(c.Type, StringComparer.Ordinal))
            .Select(c => (c.Type, c.Value))
            .OrderBy(c => c.Type, StringComparer.Ordinal)
            .ThenBy(c => c.Value, StringComparer.Ordinal);

    /// <summary>
    /// Reads the <c>exp</c> claim of a compact JWS without validating it.
    /// </summary>
    /// <param name="token">The compact JWT.</param>
    /// <param name="expiresAt">The expiry as a UTC <see cref="DateTime"/>, when one was read.</param>
    /// <returns><see langword="true"/> when the token is a three-segment JWT whose payload carries a numeric <c>exp</c>.</returns>
    internal static bool TryReadExpiry(string token, out DateTime expiresAt)
    {
        expiresAt = default;
        if (token.Length > MaximumTokenLength || !TryGetPayloadSegment(token, out var payload))
        {
            return false;
        }

        var maxLength = Base64Url.GetMaxDecodedLength(payload.Length);
        if (maxLength <= StackDecodeLimit)
        {
            Span<byte> stackBuffer = stackalloc byte[StackDecodeLimit];
            return TryDecodeExpiry(payload, stackBuffer, out expiresAt);
        }

        var rented = ArrayPool<byte>.Shared.Rent(maxLength);
        try
        {
            return TryDecodeExpiry(payload, rented, out expiresAt);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Decodes the payload segment into <paramref name="buffer"/> and reads its <c>exp</c>.</summary>
    private static bool TryDecodeExpiry(ReadOnlySpan<char> payload, Span<byte> buffer, out DateTime expiresAt)
    {
        expiresAt = default;
        // The OperationStatus overload reports a malformed segment instead of throwing.
        return Base64Url.DecodeFromChars(payload, buffer, out _, out var written) == OperationStatus.Done
            && TryReadExpClaim(buffer[..written], out expiresAt);
    }

    /// <summary>The payload of a compact JWS: the middle of exactly three segments, with a non-empty header.</summary>
    private static bool TryGetPayloadSegment(string token, out ReadOnlySpan<char> payload)
    {
        payload = default;
        var span = token.AsSpan().Trim();
        if (span.Count('.') != JwsSegmentCount - 1)
        {
            return false;
        }

        var firstDot = span.IndexOf('.');
        var rest = span[(firstDot + 1)..];
        payload = rest[..rest.IndexOf('.')];
        return firstDot > 0 && !payload.IsEmpty;
    }

    /// <summary>The top-level <c>exp</c> of a JSON payload, as seconds since the Unix epoch.</summary>
    private static bool TryReadExpClaim(ReadOnlySpan<byte> json, out DateTime expiresAt)
    {
        expiresAt = default;
        try
        {
            var reader = new Utf8JsonReader(json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isExp = reader.ValueTextEquals("exp"u8);
                reader.Read();
                if (isExp)
                {
                    return TryReadSeconds(ref reader, out expiresAt);
                }

                reader.Skip();
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A NumericDate value (a JSON number, or a number in a string) as a UTC instant.</summary>
    private static bool TryReadSeconds(ref Utf8JsonReader reader, out DateTime expiresAt)
    {
        expiresAt = default;
        double seconds;
        if (reader.TokenType == JsonTokenType.Number)
        {
            seconds = reader.GetDouble();
        }
        else if (reader.TokenType != JsonTokenType.String
            || !double.TryParse(reader.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
        {
            return false;
        }

        if (double.IsNaN(seconds) || seconds < 0 || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return false;
        }

        expiresAt = DateTime.UnixEpoch.AddSeconds(Math.Floor(seconds));
        return true;
    }
}
