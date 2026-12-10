using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Shared.Messaging;

namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>
/// Everything an origin signature covers: the hop, the subject it travels with (message or row id,
/// event or command type, a SHA-256 of the body or payload) and the restored values themselves (user
/// id, roles, permissions with any view-as claims, tenant, correlation id). Binding the subject means
/// a valid signature cannot be lifted onto another message or row.
/// </summary>
/// <param name="Hop">The hop.</param>
/// <param name="SubjectId">The message id or row id.</param>
/// <param name="SubjectType">The event name or command type.</param>
/// <param name="PayloadHash">SHA-256 of the body or payload.</param>
/// <param name="UserId">The user id as text, or null.</param>
/// <param name="Roles">The comma-separated roles, or null.</param>
/// <param name="Permissions">The captured permissions value (see <see cref="OriginClaims"/>), or null.</param>
/// <param name="TenantId">The tenant, or null.</param>
/// <param name="CorrelationId">The correlation id, or null.</param>
internal readonly record struct OriginEnvelope(
    OriginHop Hop,
    string? SubjectId,
    string? SubjectType,
    byte[] PayloadHash,
    string? UserId,
    string? Roles,
    string? Permissions,
    string? TenantId,
    string? CorrelationId)
{
    /// <summary>
    /// Gets a value indicating whether there is nothing to protect: no user, no roles, no permissions
    /// or view-as claims and no tenant restore the same anonymous context whatever the signature says.
    /// </summary>
    public bool CarriesNothing
    {
        get
        {
            if (!string.IsNullOrEmpty(UserId) || !string.IsNullOrEmpty(Roles) || !string.IsNullOrEmpty(TenantId))
            {
                return false;
            }

            var claims = OriginClaims.Parse(Permissions);
            return claims.Permissions.Count == 0 && claims.ViewAsActor is null;
        }
    }

    /// <summary>The envelope of a broker message, read from the same headers on both sides.</summary>
    /// <param name="headers">The message's headers.</param>
    /// <param name="body">The message body.</param>
    /// <returns>The envelope.</returns>
    public static OriginEnvelope ForBroker(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body)
    {
        ArgumentNullException.ThrowIfNull(headers);

        return new OriginEnvelope(
            OriginHop.Broker,
            Get(headers, BrokerHeaders.MessageId),
            Get(headers, BrokerHeaders.EventName),
            SHA256.HashData(body),
            Get(headers, MessageHeaders.UserId),
            Get(headers, MessageHeaders.UserRoles),
            Get(headers, MessageHeaders.UserPermissions),
            Get(headers, MessageHeaders.TenantId),
            Get(headers, MessageHeaders.CorrelationId));
    }

    /// <summary>The envelope of an outbox or internal-command row.</summary>
    /// <param name="hop">The row's hop.</param>
    /// <param name="rowId">The row id.</param>
    /// <param name="rowType">The stored event or command type.</param>
    /// <param name="payload">The stored payload.</param>
    /// <param name="userId">The captured user id, or null.</param>
    /// <param name="roles">The captured roles, or null.</param>
    /// <param name="permissions">The captured permissions value, or null.</param>
    /// <param name="tenantId">The captured tenant, or null.</param>
    /// <param name="correlationId">The captured correlation id, or null.</param>
    /// <returns>The envelope.</returns>
    public static OriginEnvelope ForRow(
        OriginHop hop,
        Guid rowId,
        string? rowType,
        string? payload,
        UserIdentifierType? userId,
        string? roles,
        string? permissions,
        string? tenantId,
        string? correlationId) =>
        new(
            hop,
            rowId.ToString("D", CultureInfo.InvariantCulture),
            rowType,
            SHA256.HashData(Encoding.UTF8.GetBytes(payload ?? string.Empty)),
            userId is { } id ? id.ToString(CultureInfo.InvariantCulture) : null,
            roles,
            permissions,
            tenantId,
            correlationId);

    private static string? Get(IReadOnlyDictionary<string, string> headers, string name) =>
        headers.TryGetValue(name, out var value) ? value : null;
}
