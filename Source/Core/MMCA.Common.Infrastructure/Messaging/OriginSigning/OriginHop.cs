namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>The background hop an origin travels across. Part of what is signed, so a signature made for one hop never verifies on another.</summary>
internal enum OriginHop
{
    /// <summary>A broker message (signature in the <c>MMCA-Origin-Signature</c> header).</summary>
    Broker = 0,

    /// <summary>An outbox row (signature in the row's <c>UserPermissions</c> object).</summary>
    Outbox = 1,

    /// <summary>An internal-command row (signature in the row's <c>UserPermissions</c> object).</summary>
    InternalCommand = 2,
}
