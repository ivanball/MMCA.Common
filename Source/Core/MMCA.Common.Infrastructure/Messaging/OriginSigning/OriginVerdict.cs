namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>What <see cref="OriginSigner.Verify"/> decided about one origin.</summary>
internal enum OriginVerdict
{
    /// <summary>Signing is off or unconfigured, or the origin carries nothing to protect: restore it as it is.</summary>
    NotChecked = 0,

    /// <summary>The signature verified: restore it.</summary>
    Verified = 1,

    /// <summary>Unsigned or failed, restored anyway because signing is not enforcing yet (logged as a Warning).</summary>
    Tolerated = 2,

    /// <summary>Unsigned or failed under enforcement: restore no user and none of the row's tenant (logged as an Error).</summary>
    Rejected = 3,
}
