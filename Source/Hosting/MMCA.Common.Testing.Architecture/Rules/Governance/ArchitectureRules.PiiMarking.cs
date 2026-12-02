namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// The public instance <see cref="string"/> properties, declared on a non-compiler-generated class
    /// of <paramref name="types"/>, whose name says they hold a person's personal data: the name contains
    /// one of <paramref name="contactFragments"/> or ends with one of <paramref name="personNameSuffixes"/>
    /// (both case-insensitive). The population the name-based <c>[Pii]</c> marking rule judges.
    /// </summary>
    /// <param name="types">The scanned types.</param>
    /// <param name="contactFragments">Name fragments that mark a contact detail (for example <c>Email</c>).</param>
    /// <param name="personNameSuffixes">Name endings that mark a person's name (for example <c>FirstName</c>).</param>
    /// <returns>The matching properties, distinct.</returns>
    internal static List<PropertyInfo> PersonalDataMembers(
        IEnumerable<Type> types,
        IReadOnlyCollection<string> contactFragments,
        IReadOnlyCollection<string> personNameSuffixes)
    {
        ArgumentNullException.ThrowIfNull(types);
        ArgumentNullException.ThrowIfNull(contactFragments);
        ArgumentNullException.ThrowIfNull(personNameSuffixes);

        return [.. types
            .Distinct()
            .Where(static t => t.IsClass && !t.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false))
            .SelectMany(static t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(p => p.PropertyType == typeof(string)
                && IsPersonalDataName(p.Name, contactFragments, personNameSuffixes))];
    }

    /// <summary>
    /// Personal data is marked: every property <see cref="PersonalDataMembers"/> finds carries
    /// <c>[Pii]</c> (matched by name), unless its <c>Namespace.Type.Property</c> key is allow-listed
    /// with a written reason. Without the marker <c>PiiRedactor</c> logs the value in clear text and
    /// the erasure and inventory gates never see it (ADR-005). An allow-list entry that no longer names
    /// an unmarked personal-data member is reported too, so the list cannot rot.
    /// </summary>
    /// <param name="members">The personal-data members to judge.</param>
    /// <param name="allowList">Deliberately unmarked members (full key) mapped to the reason they stay unmarked.</param>
    internal static void PersonalDataMembersCarryPii(
        IReadOnlyCollection<PropertyInfo> members,
        IReadOnlyDictionary<string, string> allowList)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(allowList);

        var unmarked = members
            .Where(static p => !p.GetCustomAttributes(inherit: true)
                .Any(static a => string.Equals(a.GetType().Name, "PiiAttribute", StringComparison.Ordinal)))
            .Select(static p => $"{p.DeclaringType!.FullName}.{p.Name}")
            .ToHashSet(StringComparer.Ordinal);

        var offenders = unmarked
            .Where(key => !allowList.ContainsKey(key))
            .Select(static key => $"  - {key} holds personal data by name but carries no [Pii]");
        var stale = allowList.Keys
            .Where(key => !unmarked.Contains(key))
            .Select(static key => $"  - allow-list entry {key} names no unmarked personal-data member; remove it");

        ArchitectureAssert.NoViolations(
            offenders.Concat(stale).Order(StringComparer.Ordinal),
            "a property holding a person's email, name, phone number or address must carry [Pii] so "
                + "PiiRedactor masks it and the erasure and inventory rules see it (ADR-005), or be allow-listed with a reason");
    }

    private static bool IsPersonalDataName(
        string propertyName,
        IReadOnlyCollection<string> contactFragments,
        IReadOnlyCollection<string> personNameSuffixes) =>
        contactFragments.Any(f => propertyName.Contains(f, StringComparison.OrdinalIgnoreCase))
        || personNameSuffixes.Any(n => propertyName.EndsWith(n, StringComparison.OrdinalIgnoreCase));
}
