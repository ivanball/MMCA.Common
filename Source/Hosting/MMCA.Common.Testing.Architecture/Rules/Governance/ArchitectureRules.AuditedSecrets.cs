namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>The full name of the audit-trail opt-in marker an audited entity implements.</summary>
    private const string AuditedEntityFullName = "MMCA.Common.Domain.Interfaces.IAuditedEntity";

    /// <summary>Property-name endings (ordinal) that say the value is a secret or credential.</summary>
    private static readonly string[] SecretPropertySuffixes = ["Hash", "Secret", "Token", "Salt", "Password"];

    /// <summary>The markers that make the audit trail record the redaction placeholder for a property.</summary>
    private static readonly string[] AuditRedactionMarkerNames = ["SensitiveAttribute", "PiiAttribute"];

    /// <summary>
    /// Audited secrets are redacted: on every <c>IAuditedEntity</c> in the repo's Domain assemblies, a
    /// property of any visibility whose name ends in <c>Hash</c>, <c>Secret</c>, <c>Token</c>, <c>Salt</c> or
    /// <c>Password</c> carries <c>[Sensitive]</c> or <c>[Pii]</c>.
    /// </summary>
    /// <param name="map">The repo's architecture map.</param>
    public static void AuditedSecretsAreMarked(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        AuditedSecretsAreMarked(map.OfLayer(Layer.Domain).SelectMany(a => a.LoadableTypes));
    }

    /// <summary>
    /// Audited secrets are redacted, over an explicit type population: on every class implementing
    /// <c>IAuditedEntity</c>, an instance property whose name ends in <c>Hash</c>, <c>Secret</c>,
    /// <c>Token</c>, <c>Salt</c> or <c>Password</c> carries <c>[Sensitive]</c> or <c>[Pii]</c>. Without
    /// a marker the audit trail writes the old and new values of the secret in readable form, a copy
    /// of the credential that outlives every rotation. Types that are not audited are out of scope,
    /// and so are properties that cannot hold a secret value: only a <see cref="string"/> or a
    /// <see cref="byte"/> array is checked, so a flag such as <c>bool HasLocalPassword</c> is not.
    /// Visibility does not matter, because an internal or private property can be a mapped column too,
    /// one declared on a base class included; an explicit interface member cannot, so it is skipped.
    /// </summary>
    /// <param name="types">The types to check.</param>
    public static void AuditedSecretsAreMarked(IEnumerable<Type> types)
    {
        ArgumentNullException.ThrowIfNull(types);

        var violations = types
            .Where(IsAuditedEntity)
            .SelectMany(static t => InstancePropertiesOfAnyVisibility(t)
                .Where(static p => p.GetIndexParameters().Length == 0
                    && !p.Name.Contains('.', StringComparison.Ordinal)
                    && (p.PropertyType == typeof(string) || p.PropertyType == typeof(byte[]))
                    && SecretPropertySuffixes.Any(s => p.Name.EndsWith(s, StringComparison.Ordinal))
                    && !IsRedactedByTheAuditTrail(p))
                .Select(p => $"  - {t.FullName}.{p.Name} is audited and named like a secret, but carries neither [Sensitive] nor [Pii]"))
            .Distinct(StringComparer.Ordinal);

        ArchitectureAssert.NoViolations(violations,
            "a secret on an IAuditedEntity must carry [Sensitive] (or [Pii]) so the audit trail records the redaction placeholder instead of its value");
    }

    /// <summary>
    /// The number of distinct <c>IAuditedEntity</c> classes in the map's Domain assemblies, the population
    /// <see cref="AuditedSecretsAreMarked(IArchitectureMap)"/> judges. Used by
    /// <see cref="AuditedSecretConventionTestsBase"/> as a non-vacuity guard.
    /// </summary>
    /// <param name="map">The repo's architecture map.</param>
    /// <returns>The count of distinct audited entity classes.</returns>
    internal static int AuditedEntityCount(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        return map.OfLayer(Layer.Domain)
            .SelectMany(assembly => assembly.LoadableTypes)
            .Where(IsAuditedEntity)
            .Distinct()
            .Count();
    }

    /// <summary>True for a class implementing the audit-trail opt-in marker.</summary>
    private static bool IsAuditedEntity(Type type) =>
        type.IsClass
        && type.GetInterfaces().Any(static i => string.Equals(i.FullName, AuditedEntityFullName, StringComparison.Ordinal));

    /// <summary>
    /// Every instance property of a type and its base classes, walked level by level because reflection
    /// leaves a base class's private members out of a derived type's list.
    /// </summary>
    private static IEnumerable<PropertyInfo> InstancePropertiesOfAnyVisibility(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var property in current.GetProperties(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                yield return property;
            }
        }
    }

    // Attribute.GetCustomAttributes walks an override back to the base declaration (the PropertyInfo
    // instance method ignores inherit for properties), matching the lookup of the audit trail itself.
    private static bool IsRedactedByTheAuditTrail(PropertyInfo property) =>
        Attribute.GetCustomAttributes(property, inherit: true)
            .Any(static a => AuditRedactionMarkerNames.Contains(a.GetType().Name, StringComparer.Ordinal));
}
