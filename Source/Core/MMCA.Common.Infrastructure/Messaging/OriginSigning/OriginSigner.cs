using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Infrastructure.Context;

namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>
/// Signs and verifies the origin a background hop restores (STRIDE-S-001/T-001): an HMAC-SHA256 under
/// a configured key over the <see cref="OriginEnvelope"/>, written as <c>v1.{keyId}.{mac}</c> (the MAC
/// base64url). Before this, the user id, roles, permissions and tenant on a broker message or an outbox
/// or internal-command row were trusted as written, so anyone able to publish to the broker or write to
/// one of those tables could run a handler as any user, permission set and tenant.
/// </summary>
/// <remarks>
/// <para>
/// Inactive (signs nothing, verifies nothing) when <see cref="OriginSigningSettings.Mode"/> is
/// <see cref="OriginSigningMode.Off"/> or no key is configured. An origin that carries nothing (no user,
/// roles, permissions or tenant) is neither signed nor checked: it restores the anonymous context
/// whatever it claims.
/// </para>
/// <para>
/// The signed fields are length-prefixed, so no value can be shifted into its neighbor to forge a
/// different origin with the same MAC, and the permissions are signed as <see cref="OriginClaims.Parse"/>
/// reads them, so the JSON layout (and the <c>sig</c> member a row adds) is not part of the input.
/// </para>
/// </remarks>
internal sealed partial class OriginSigner
{
    /// <summary>The signature format version, the first dotted segment.</summary>
    internal const string Version = "v1";

    private const int MacLength = 32;

    private const string VerifiedOutcome = "verified";

    private static readonly byte[] Domain = "mmca-origin"u8.ToArray();

    private readonly OriginSigningSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OriginSigner> _logger;
    private readonly Dictionary<string, byte[]> _keys;
    private readonly string? _currentKeyId;

    public OriginSigner(IOptions<OriginSigningSettings> options, TimeProvider timeProvider, ILogger<OriginSigner>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _settings = options.Value;
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger<OriginSigner>.Instance;
        _keys = _settings.Keys
            .Where(pair => pair.Value is { Length: > 0 })
            .ToDictionary(pair => pair.Key, pair => Encoding.UTF8.GetBytes(pair.Value), StringComparer.Ordinal);
        _currentKeyId = _settings.CurrentKeyId is { } current && _keys.ContainsKey(current) ? current : null;
    }

    /// <summary>Gets a value indicating whether origins are signed and verified at all.</summary>
    internal bool IsActive => _settings.Mode != OriginSigningMode.Off && _currentKeyId is not null;

    /// <summary>
    /// Gets a value indicating whether an enforcing configuration is still inside its grace window
    /// (<see cref="OriginSigningSettings.EnforceAfterUtc"/> not yet reached).
    /// </summary>
    internal bool IsGraceOpen =>
        IsActive
        && _settings.Mode == OriginSigningMode.Enforce
        && _settings.EnforceAfterUtc is { } cutoff
        && _timeProvider.GetUtcNow() < cutoff;

    private bool IsEnforcing =>
        _settings.Mode == OriginSigningMode.Enforce
        && (_settings.EnforceAfterUtc is not { } cutoff || _timeProvider.GetUtcNow() >= cutoff);

    /// <summary>Signs <paramref name="envelope"/> with the current key.</summary>
    /// <param name="envelope">What to sign.</param>
    /// <returns>The signature, or null when signing is inactive or the origin carries nothing.</returns>
    internal string? Sign(in OriginEnvelope envelope)
    {
        if (!IsActive || envelope.CarriesNothing)
        {
            return null;
        }

        var keyId = _currentKeyId!;
        var mac = ComputeMac(_keys[keyId], envelope);
        return string.Concat(Version, ".", keyId, ".", Base64Url.EncodeToString(mac));
    }

    /// <summary>
    /// Verifies <paramref name="signature"/> over <paramref name="envelope"/> against every configured key
    /// it names, and decides what the hop restores. Every checked origin is counted; a tolerated one logs
    /// a Warning and a rejected one an Error.
    /// </summary>
    /// <param name="envelope">The origin as it arrived.</param>
    /// <param name="signature">The signature it carried, or null.</param>
    /// <returns>The verdict.</returns>
    internal OriginVerdict Verify(in OriginEnvelope envelope, string? signature)
    {
        if (!IsActive || envelope.CarriesNothing)
        {
            return OriginVerdict.NotChecked;
        }

        var outcome = Check(envelope, signature);
        var hop = envelope.Hop.WireName();
        if (outcome == VerifiedOutcome)
        {
            Count(hop, outcome, "accepted");
            return OriginVerdict.Verified;
        }

        if (IsEnforcing)
        {
            Count(hop, outcome, "rejected");
            LogRejected(_logger, hop, envelope.SubjectType ?? "<none>", envelope.SubjectId ?? "<none>", outcome);
            return OriginVerdict.Rejected;
        }

        Count(hop, outcome, "accepted");
        LogTolerated(_logger, hop, envelope.SubjectType ?? "<none>", envelope.SubjectId ?? "<none>", outcome, _settings.Mode, _settings.EnforceAfterUtc);
        return OriginVerdict.Tolerated;
    }

    private string Check(in OriginEnvelope envelope, string? signature)
    {
        if (string.IsNullOrEmpty(signature))
        {
            return "unsigned";
        }

        var parts = signature.Split('.');
        if (parts.Length != 3 || !string.Equals(parts[0], Version, StringComparison.Ordinal))
        {
            return "malformed";
        }

        if (!_keys.TryGetValue(parts[1], out var key))
        {
            return "unknown-key";
        }

        // IsValid first: the decoder throws, rather than returning false, on a character outside the
        // alphabet, and the signature is attacker-supplied.
        if (!Base64Url.IsValid(parts[2], out var length) || length != MacLength)
        {
            return "malformed";
        }

        Span<byte> presented = stackalloc byte[MacLength];
        Base64Url.DecodeFromChars(parts[2], presented);

        return CryptographicOperations.FixedTimeEquals(presented, ComputeMac(key, envelope))
            ? VerifiedOutcome
            : "mismatch";
    }

    private static byte[] ComputeMac(byte[] key, in OriginEnvelope envelope)
    {
        var claims = OriginClaims.Parse(envelope.Permissions);
        var buffer = new ArrayBufferWriter<byte>(512);

        WriteBytes(buffer, Domain);
        WriteString(buffer, Version);
        WriteString(buffer, envelope.Hop.WireName());
        WriteString(buffer, envelope.SubjectId);
        WriteString(buffer, envelope.SubjectType);
        WriteBytes(buffer, envelope.PayloadHash);
        WriteString(buffer, envelope.UserId);
        WriteString(buffer, envelope.Roles);
        WriteInt32(buffer, claims.Permissions.Count);
        foreach (var permission in claims.Permissions)
        {
            WriteString(buffer, permission);
        }

        WriteString(buffer, claims.ViewAsActor);
        WriteString(buffer, claims.ViewAsGrant);
        WriteString(buffer, envelope.TenantId);
        WriteString(buffer, envelope.CorrelationId);

        return HMACSHA256.HashData(key, buffer.WrittenSpan);
    }

    /// <summary>An empty value and a missing one sign alike: transports drop empty headers.</summary>
    private static void WriteString(ArrayBufferWriter<byte> buffer, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            WriteInt32(buffer, -1);
            return;
        }

        WriteBytes(buffer, Encoding.UTF8.GetBytes(value));
    }

    private static void WriteBytes(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> value)
    {
        WriteInt32(buffer, value.Length);
        buffer.Write(value);
    }

    private static void WriteInt32(ArrayBufferWriter<byte> buffer, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(sizeof(int)), value);
        buffer.Advance(sizeof(int));
    }

    private static void Count(string hop, string outcome, string action) =>
        OriginSigningMetrics.Verifications.Add(
            1,
            new KeyValuePair<string, object?>("hop", hop),
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("action", action));

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The origin of {Hop} {SubjectType} {SubjectId} is {Outcome}; restored anyway because origin signing is not enforcing yet (Mode {Mode}, EnforceAfterUtc {EnforceAfterUtc}).")]
    private static partial void LogTolerated(
        ILogger logger,
        string hop,
        string subjectType,
        string subjectId,
        string outcome,
        OriginSigningMode mode,
        DateTimeOffset? enforceAfterUtc);

    // A refused origin is a possible forgery, not a delivery that ran out of attempts, so this text stays
    // clear of the wording a dead-letter alert matches. Hosts alert on "and origin signing is enforced".
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The origin of {Hop} {SubjectType} {SubjectId} is {Outcome} and origin signing is enforced: a row runs with no user and none of its tenant, and a broker message is refused without running its handlers. A party able to publish to the broker or write that table may be forging an identity; check the key configuration of every service first.")]
    private static partial void LogRejected(ILogger logger, string hop, string subjectType, string subjectId, string outcome);
}
