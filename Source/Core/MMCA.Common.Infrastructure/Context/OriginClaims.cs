using System.Security.Claims;
using System.Text;
using System.Text.Json;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Infrastructure.Context;

/// <summary>
/// The claims a background hop carries beside the user id and roles, in the one value the
/// <c>UserPermissions</c> columns and the <c>MMCA-User-Permissions</c> header hold: the
/// <see cref="AuthClaimTypes.Permission"/> claims, and for a view-as caller (ADR-137) the
/// <see cref="AuthClaimTypes.ViewAsActor"/> and <see cref="AuthClaimTypes.ViewAsGrant"/> claims.
/// </summary>
/// <remarks>
/// <para>
/// An ordinary caller is written as a JSON array of permission names, the form every earlier version
/// wrote and reads. A view-as caller is written as an object
/// (<c>{"permissions":[...],"act_sub":"...","vag":"..."}</c>) so the restored principal still reads
/// as view-as and <c>ViewAsCommandDecorator</c> refuses the deferred command exactly as it refuses
/// the inline one. Without the marker, a row written during a view-as request ran later as the viewed
/// user with full write rights.
/// </para>
/// <para>
/// A reader on an earlier version cannot parse the object and restores no permissions from it, so
/// mixed versions during a rollout lose permissions on view-as rows; they never gain any.
/// </para>
/// <para>
/// An outbox or internal-command row whose origin is signed (STRIDE-S-001/T-001, see
/// <c>OriginSigner</c>) is always written as the object, with the signature as a <c>sig</c> member
/// (<see cref="WithSignature"/>). The signature covers the permissions and view-as claims as
/// <see cref="Parse"/> reads them, never the JSON layout, so it is not part of what it signs. A
/// broker message carries its signature in its own header instead.
/// </para>
/// </remarks>
internal static class OriginClaims
{
    private const string PermissionsProperty = "permissions";

    private const string SignatureProperty = "sig";

    /// <summary>
    /// Captures the principal's permission claims (distinct, in claim order, nothing dropped: a
    /// missing permission denies a deferred command the inline request was allowed to run) and, for
    /// a view-as caller, the view-as claims.
    /// </summary>
    /// <param name="principal">The capturing principal, or null.</param>
    /// <returns>The captured value, or null when there is nothing to carry.</returns>
    internal static string? Flatten(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return null;
        }

        string[] permissions =
        [
            .. principal.FindAll(AuthClaimTypes.Permission)
                .Select(claim => claim.Value)
                .Where(value => value.Length > 0)
                .Distinct(StringComparer.Ordinal),
        ];

        // Presence is what makes a request read-only (IsViewAs), so a present claim is carried even
        // with an empty value.
        if (principal.FindFirst(AuthClaimTypes.ViewAsActor) is not { } actor)
        {
            return permissions.Length == 0 ? null : JsonSerializer.Serialize(permissions);
        }

        return WriteObject(permissions, actor.Value, principal.FindFirst(AuthClaimTypes.ViewAsGrant)?.Value, signature: null);
    }

    /// <summary>
    /// Returns <paramref name="captured"/> rewritten as the object form with <paramref name="signature"/>
    /// as its <c>sig</c> member, keeping the permissions and view-as claims exactly as
    /// <see cref="Parse"/> reads them (so the signature computed over them still verifies).
    /// </summary>
    /// <param name="captured">The value <see cref="Flatten"/> wrote, or null.</param>
    /// <param name="signature">The signature to carry.</param>
    /// <returns>The object form carrying the signature.</returns>
    internal static string WithSignature(string? captured, string signature)
    {
        var claims = Parse(captured);
        return WriteObject(claims.Permissions, claims.ViewAsActor, claims.ViewAsGrant, signature);
    }

    private static string WriteObject(IReadOnlyList<string> permissions, string? actor, string? grant, string? signature)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray(PermissionsProperty);
            foreach (var permission in permissions)
            {
                writer.WriteStringValue(permission);
            }

            writer.WriteEndArray();
            if (actor is not null)
            {
                writer.WriteString(AuthClaimTypes.ViewAsActor, actor);
                if (grant is not null)
                {
                    writer.WriteString(AuthClaimTypes.ViewAsGrant, grant);
                }
            }

            if (signature is not null)
            {
                writer.WriteString(SignatureProperty, signature);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Reads back what <see cref="Flatten"/> wrote, in either form. A malformed value is a writer
    /// bug, not a reason to fail the hop, so it yields no permissions and no view-as marker.
    /// </summary>
    /// <param name="captured">The stored value, or null.</param>
    /// <returns>The permission names and the view-as claims, if any.</returns>
    internal static Captured Parse(string? captured)
    {
        if (string.IsNullOrEmpty(captured))
        {
            return Captured.None;
        }

        try
        {
            using var document = JsonDocument.Parse(captured);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                return new Captured(Names(root), ViewAsActor: null, ViewAsGrant: null, Signature: null);
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return Captured.None;
            }

            string[] names = root.TryGetProperty(PermissionsProperty, out var permissions) ? Names(permissions) : [];
            return new Captured(
                names,
                StringOrNull(root, AuthClaimTypes.ViewAsActor),
                StringOrNull(root, AuthClaimTypes.ViewAsGrant),
                StringOrNull(root, SignatureProperty));
        }
        catch (JsonException)
        {
            return Captured.None;
        }
        catch (InvalidOperationException)
        {
            // A non-string element where a name belongs: as malformed as unparsable JSON.
            return Captured.None;
        }
    }

    private static string[] Names(JsonElement array) =>
        array.ValueKind != JsonValueKind.Array
            ? []
            : [.. array.EnumerateArray().Select(element => element.GetString()).OfType<string>().Where(value => value.Length > 0)];

    private static string? StringOrNull(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The claims read back from a captured value.</summary>
    /// <param name="Permissions">The permission names.</param>
    /// <param name="ViewAsActor">The staff user behind a view-as capture, or null for an ordinary caller.</param>
    /// <param name="ViewAsGrant">The view-as grant id, or null.</param>
    /// <param name="Signature">The origin signature a signed row carries, or null.</param>
    internal sealed record Captured(IReadOnlyList<string> Permissions, string? ViewAsActor, string? ViewAsGrant, string? Signature)
    {
        /// <summary>Nothing captured.</summary>
        public static readonly Captured None = new([], null, null, null);

        /// <summary>Gets the claims to add to a rebuilt principal.</summary>
        /// <returns>The permission claims, then the view-as claims when the capture was view-as.</returns>
        public IEnumerable<Claim> ToClaims()
        {
            foreach (var permission in Permissions)
            {
                yield return new Claim(AuthClaimTypes.Permission, permission);
            }

            if (ViewAsActor is null)
            {
                yield break;
            }

            yield return new Claim(AuthClaimTypes.ViewAsActor, ViewAsActor);
            if (ViewAsGrant is not null)
            {
                yield return new Claim(AuthClaimTypes.ViewAsGrant, ViewAsGrant);
            }
        }
    }
}
