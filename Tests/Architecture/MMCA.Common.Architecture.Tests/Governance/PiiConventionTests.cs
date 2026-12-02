using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance;

/// <summary>
/// PII rules (ADR-005, rubric section 30) over the framework's own assemblies.
/// <list type="bullet">
///   <item>The inherited <see cref="PiiConventionTestsBase"/> rule: an entity with a <c>[Pii]</c>
///   property must implement <c>IAnonymizable</c>, so it has an erasure path.</item>
///   <item>The inherited marking rule, pointed at the framework's population so the scan is not
///   structurally vacuous here: every string property whose name says it holds a person's email, name,
///   phone number or address, declared on a class in MMCA.Common's Domain assembly or in the auth, user
///   and notification namespaces of its Application assembly, carries <c>[Pii]</c>. Without the marker,
///   <c>PiiRedactor</c> logs the value in clear text and the erasure rule above never sees it.</item>
///   <item>The inherited reverse rule (what <c>Anonymize()</c> overwrites must carry <c>[Pii]</c>), run
///   over the framework's own anonymizable entity, <see cref="RefreshSession"/>. The framework has no
///   module Domain assembly, so the inherited coverage fact scans nothing here; this sample is what
///   keeps the reverse rule exercised against a real entity in this repo.</item>
/// </list>
/// The Shared assembly is out of scope: it does not reference Domain, where <c>[Pii]</c> lives, so a
/// Shared DTO cannot carry the marker. The redaction + erasure machinery itself is proven end to end
/// by <see cref="PiiErasureContractFitnessTests"/>.
/// </summary>
public sealed class PiiConventionTests : PiiConventionTestsBase
{
    /// <summary>Application namespaces whose types carry a data subject's personal data.</summary>
    private static readonly string[] PersonalDataApplicationNamespaces =
    [
        "MMCA.Common.Application.Auth",
        "MMCA.Common.Application.Users",
        "MMCA.Common.Application.Notifications",
    ];

    protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

    /// <summary>
    /// The framework's whole Domain layer plus the auth, user and notification namespaces of its
    /// Application layer (the base default, the module Domain assemblies, is empty in this repo).
    /// </summary>
    protected override IEnumerable<Type> PersonalDataTypes =>
        Map.OfLayer(Layer.Domain).SelectMany(static a => a.GetTypes())
            .Concat(Map.OfLayer(Layer.Application)
                .SelectMany(static a => a.GetTypes())
                .Where(static t => PersonalDataApplicationNamespaces.Any(ns => t.Namespace is { } typeNamespace
                    && (string.Equals(typeNamespace, ns, StringComparison.Ordinal)
                        || typeNamespace.StartsWith(ns + ".", StringComparison.Ordinal)))));

    /// <summary>The framework's measured count of personal-data members, so the marking scan stays non-vacuous.</summary>
    protected override int MinimumPersonalDataMembers => 7;

    protected override IReadOnlyDictionary<Type, Func<object>> AnonymizableSamples { get; } =
        new Dictionary<Type, Func<object>>
        {
            [typeof(RefreshSession)] = static () =>
            {
                var session = RefreshSession
                    .Create(
                        userId: 1,
                        refreshToken: "refresh-token",
                        createdAt: new DateTime(2026, 10, 19, 0, 0, 0, DateTimeKind.Utc),
                        expiresAt: new DateTime(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc),
                        ipAddress: "203.0.113.7",
                        userAgent: "Mozilla/5.0 (fixture)")
                    .Value!;

                // Populated so the device members move under Anonymize() and the reverse rule checks them.
                session.RecordDevice(new DeviceMetadata("install-1", "Fixture phone", "Pixel 8", "Google", "Android", "Phone", "Physical"));
                return session;
            },
        };
}
