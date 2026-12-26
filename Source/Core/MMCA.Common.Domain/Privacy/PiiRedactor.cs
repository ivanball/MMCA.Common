using System.Collections.Concurrent;
using System.Reflection;
using MMCA.Common.Domain.Attributes;

namespace MMCA.Common.Domain.Privacy;

/// <summary>
/// The shared answer to "does this type carry personal data?" for the <see cref="PiiAttribute"/>
/// contract (see ADR-005), plus the placeholder written in place of a masked value. The audit trail
/// (<c>AuditTrailSaveChangesInterceptor</c>) uses both: it asks <see cref="HasPii(Type)"/> per
/// entity type and records <see cref="RedactedToken"/> on both sides of a change to a
/// <see cref="PiiAttribute"/> or <c>SensitiveAttribute</c> property.
/// </summary>
/// <remarks>
/// A masked value is replaced wholesale with <see cref="RedactedToken"/>, not truncated or hashed,
/// because even a value's length or hash can leak information about a data subject. The answer per
/// type is cached, so asking on a hot save path costs one dictionary read.
/// </remarks>
public static class PiiRedactor
{
    /// <summary>The placeholder substituted for every masked value.</summary>
    public const string RedactedToken = "[REDACTED]";

    private static readonly ConcurrentDictionary<Type, bool> Cache = new();

    /// <summary>
    /// Indicates whether <paramref name="type"/> declares any <see cref="PiiAttribute"/>-marked
    /// readable property, whatever its visibility: an internal column, a private one declared on a base
    /// class and an override of a marked base property all count.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns><see langword="true"/> if at least one property carries <see cref="PiiAttribute"/>.</returns>
    public static bool HasPii(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return Cache.GetOrAdd(type, static t =>
            DeclaredProperties(t)
                .Any(static p => p.GetIndexParameters().Length == 0
                    // Attribute.IsDefined walks an override back to the base declaration (the
                    // PropertyInfo instance method ignores inherit for properties), so a derived
                    // type overriding a [Pii] property without repeating the marker still counts.
                    && Attribute.IsDefined(p, typeof(PiiAttribute), inherit: true)));
    }

    /// <summary>
    /// Every readable instance property of <paramref name="type"/> and its base classes. Walked level by
    /// level, because reflection leaves a base class's private members out of a derived type's list.
    /// </summary>
    private static IEnumerable<PropertyInfo> DeclaredProperties(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var property in current.GetTypeInfo().DeclaredProperties.Where(static p => p.GetMethod is { IsStatic: false }))
            {
                yield return property;
            }
        }
    }
}
