using System.Diagnostics.Metrics;

namespace MMCA.Common.API.Controllers.Administration;

/// <summary>
/// The administrative-action counter, <c>mmca.auth.admin_action</c>, on the <see cref="MeterName"/>
/// meter beside the sign-in, refresh-reuse and lockout counters. A host exports it by registering the
/// meter name, which the Aspire service defaults do (the name is duplicated as a literal there and in
/// MMCA.Common.Application and MMCA.Common.Infrastructure, which declare the other instruments, because
/// none of them references this package).
/// </summary>
/// <remarks>
/// Recorded by the administration controllers once per COMPLETED action, after the service reported
/// success, so a refused or failed request is never counted. The only tag is the low-cardinality
/// <see cref="ActionTag"/>: never a user id, an address or a client IP.
/// </remarks>
internal static class AdminActionMetrics
{
    /// <summary>OpenTelemetry meter name shared by the authentication instruments.</summary>
    internal const string MeterName = "MMCA.Common.Auth";

    /// <summary>The tag naming the action.</summary>
    internal const string ActionTag = "action";

    /// <summary>An account's roles were replaced.</summary>
    internal const string RoleChange = "role_change";

    /// <summary>An account was locked.</summary>
    internal const string Lock = "lock";

    /// <summary>An account was unlocked.</summary>
    internal const string Unlock = "unlock";

    /// <summary>A machine client was created.</summary>
    internal const string MachineClientCreate = "machine_client_create";

    /// <summary>A machine client's secret was rotated.</summary>
    internal const string MachineClientRotate = "machine_client_rotate";

    /// <summary>A view-as grant was started.</summary>
    internal const string ViewAsStart = "view_as_start";

    /// <summary>An account's lost second factor was removed.</summary>
    internal const string TwoFactorRemove = "two_factor_remove";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> AdminActions = Meter.CreateCounter<long>(
        "mmca.auth.admin_action",
        unit: "{action}",
        description: "Count of completed administrative actions, tagged by action.");

    /// <summary>Records one completed administrative action.</summary>
    /// <param name="action">One of the action constants on this type.</param>
    internal static void Record(string action) =>
        AdminActions.Add(1, new KeyValuePair<string, object?>(ActionTag, action));
}
