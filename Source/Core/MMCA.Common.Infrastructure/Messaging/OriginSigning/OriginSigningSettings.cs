namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>
/// Origin signing (<c>MessageBus:OriginSigning</c>): an HMAC-SHA256 over the identity a background hop
/// restores, so a party that can publish to the broker or write to an outbox or internal-command table
/// cannot run a handler as any user, permission set or tenant it chooses.
/// </summary>
/// <remarks>
/// <para>
/// <b>Keys</b> are opaque secrets supplied by the host (a Key Vault secret, never a value in source),
/// at least <see cref="MinimumKeyLength"/> characters each, named by a key id. One of them,
/// <see cref="CurrentKeyId"/>, signs; every one of them verifies, so a key is rotated by adding the new
/// one, moving <see cref="CurrentKeyId"/> to it, and removing the old one once nothing signed with it is
/// still in flight. Never reuse a token signing key here.
/// </para>
/// <para>
/// <b>Rollout in one deployment:</b> ship the keys with <see cref="Mode"/> set to
/// <see cref="OriginSigningMode.Enforce"/> and <see cref="EnforceAfterUtc"/> a fixed instant 24 to 48 hours
/// after the deployment. Until then unsigned messages and rows written by the previous version are
/// accepted with a Warning; from then on they are refused, with no restart and no second deployment.
/// Every service of an application must ship the keys in the same deployment, since a publisher
/// without them sends unsigned messages that the others will refuse after the cutoff.
/// </para>
/// </remarks>
public sealed class OriginSigningSettings
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "MessageBus:OriginSigning";

    /// <summary>The shortest key accepted, in characters.</summary>
    public const int MinimumKeyLength = 32;

    /// <summary>Gets or sets how origins are signed and verified. Defaults to <see cref="OriginSigningMode.Permissive"/>.</summary>
    public OriginSigningMode Mode { get; set; } = OriginSigningMode.Permissive;

    /// <summary>
    /// Gets or sets the instant from which <see cref="OriginSigningMode.Enforce"/> refuses unsigned or
    /// failed origins; before it, Enforce behaves as Permissive. Null enforces at once. Use a fixed
    /// value: a value computed at deploy time would reopen the grace window on every deployment.
    /// </summary>
    public DateTimeOffset? EnforceAfterUtc { get; set; }

    /// <summary>Gets or sets the id of the key that signs. Required when <see cref="Keys"/> holds any key.</summary>
    public string? CurrentKeyId { get; set; }

    /// <summary>Gets the keys by id (letters, digits, <c>-</c> and <c>_</c>). Every key verifies; the current one also signs.</summary>
    public IDictionary<string, string> Keys { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
