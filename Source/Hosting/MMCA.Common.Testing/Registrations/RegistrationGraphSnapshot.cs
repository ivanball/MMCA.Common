using System.Reflection;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.Testing.Registrations;

/// <summary>
/// Serializes a service collection into a stable, line-per-registration text form that does not
/// depend on HOW services were registered or decorated, so two registration mechanisms can be
/// compared for the graph they produce rather than the descriptors they write.
/// </summary>
/// <remarks>
/// <para>
/// Each non-keyed descriptor becomes one line, in registration order: its service type, its
/// lifetime, and what it resolves to. A plain registration prints its implementation type or
/// instance type. A factory written by a decoration or scanning mechanism (Scrutor, or the
/// framework's own <c>ServiceCollectionDecoration</c>) is evaluated against a lenient provider that
/// hands every dependency a test double, and prints either the type it forwards to or the decorator
/// chain it builds, outermost first, ending at the concrete implementation. Any other factory is
/// opaque and prints as <c>factory</c>. Keyed descriptors that a decorated factory consumed (the
/// mechanism's private copy of the original) are mechanism detail and are left out; every other
/// keyed descriptor prints with its key.
/// </para>
/// <para>
/// Typical use: capture a host's registrations on one framework version, commit the text, and
/// assert the next version produces the same text, so a change in decoration order, lifetime or
/// scan coverage is a reviewable diff instead of a runtime surprise.
/// </para>
/// <para>
/// A graph in which a singleton holds a scoped service is refused: both capture methods run
/// <see cref="ScopedCaptureCheck"/> first and throw with its findings.
/// </para>
/// </remarks>
public static class RegistrationGraphSnapshot
{
    /// <summary>
    /// Captures the registration graph of <paramref name="services"/> as one line per registration.
    /// </summary>
    /// <param name="services">The service collection to describe. It is read, never modified.</param>
    /// <returns>The lines, in registration order.</returns>
    /// <exception cref="InvalidOperationException">A singleton holds a scoped service; the message names each one.</exception>
    public static IReadOnlyList<string> Capture(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        ThrowOnScopedCapture(services);

        var descriptors = services.ToList();
        var provider = new LenientServiceProvider(descriptors);
        var lines = new List<(ServiceDescriptor Descriptor, string Line)>(descriptors.Count);

        foreach (var descriptor in descriptors.Where(d => !d.IsKeyedService))
        {
            lines.Add((descriptor, Describe(descriptor, provider)));
        }

        var result = new List<string>(lines.Count);
        result.AddRange(lines.Select(entry => entry.Line));

        foreach (var keyed in descriptors.Where(d => d.IsKeyedService && !provider.ConsumedKeyed.Contains(d)))
        {
            result.Add($"{TypeName(keyed.ServiceType)} [{keyed.Lifetime}] key={keyed.ServiceKey} {DescribeKeyedTarget(keyed)}");
        }

        return result;
    }

    /// <summary>Captures the graph as one newline-joined string, convenient for a golden file.</summary>
    /// <param name="services">The service collection to describe.</param>
    /// <returns>The snapshot text, one registration per line, ending with a newline.</returns>
    /// <exception cref="InvalidOperationException">A singleton holds a scoped service; the message names each one.</exception>
    public static string CaptureText(IServiceCollection services)
    {
        var builder = new StringBuilder();
        foreach (var line in Capture(services))
        {
            builder.Append(line).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>Formats a type as its namespace-qualified name with generic arguments spelled out.</summary>
    /// <param name="type">The type to format.</param>
    /// <returns>The formatted name, e.g. <c>System.Collections.Generic.List&lt;System.Int32&gt;</c>.</returns>
    public static string TypeName(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        var name = QualifiedName(type);

        var tick = name.AsSpan().LastIndexOf('`');
        if (tick >= 0)
        {
            name = name[..tick];
        }

        if (!type.IsGenericType)
        {
            return name;
        }

        var arguments = type.IsGenericTypeDefinition
            ? string.Join(",", type.GetGenericArguments().Select(_ => string.Empty))
            : string.Join(", ", type.GetGenericArguments().Select(TypeName));

        return name + "<" + arguments + ">";
    }

    private static void ThrowOnScopedCapture(IServiceCollection services)
    {
        var captures = ScopedCaptureCheck.Find(services);
        if (captures.Count > 0)
        {
            throw new InvalidOperationException(
                "A singleton must not hold a scoped service: it would keep one instance for the life of the process. "
                + "Take IServiceScopeFactory and open a scope per call, or register the singleton as scoped.\n  - "
                + string.Join("\n  - ", captures));
        }
    }

    private static string QualifiedName(Type type)
    {
        if (type.IsNested && type.DeclaringType is not null)
        {
            return TypeName(type.DeclaringType) + "." + type.Name;
        }

        return type.Namespace is null ? type.Name : type.Namespace + "." + type.Name;
    }

    private static string Describe(ServiceDescriptor descriptor, LenientServiceProvider provider)
    {
        var head = $"{TypeName(descriptor.ServiceType)} [{descriptor.Lifetime}]";

        if (descriptor.ImplementationType is not null)
        {
            return head + " type " + TypeName(descriptor.ImplementationType);
        }

        if (descriptor.ImplementationInstance is not null)
        {
            return head + " instance " + TypeName(descriptor.ImplementationInstance.GetType());
        }

        var factory = descriptor.ImplementationFactory!;
        if (!IsMechanismFactory(factory, depth: 0))
        {
            return head + " factory";
        }

        return head + " " + provider.Evaluate(descriptor);
    }

    private static string DescribeKeyedTarget(ServiceDescriptor keyed)
    {
        if (keyed.KeyedImplementationType is not null)
        {
            return "type " + TypeName(keyed.KeyedImplementationType);
        }

        return keyed.KeyedImplementationInstance is not null
            ? "instance " + TypeName(keyed.KeyedImplementationInstance.GetType())
            : "factory";
    }

    /// <summary>
    /// Whether a factory was written by a decoration or scanning mechanism rather than by
    /// application code: anything in the Scrutor assembly, or the framework's
    /// <c>ServiceCollectionDecoration</c> (a linked internal source, so it is matched by name). A
    /// keyed-style factory registered without a key is wrapped by
    /// <see cref="ServiceDescriptor"/> in a closure of its own, so the delegates that closure
    /// captured are inspected too.
    /// </summary>
    internal static bool IsMechanismFactory(Delegate factory, int depth = 0)
    {
        for (var type = factory.Method.DeclaringType; type is not null; type = type.DeclaringType)
        {
            if (string.Equals(type.Assembly.GetName().Name, "Scrutor", StringComparison.Ordinal)
                || type.Name.StartsWith("ServiceCollectionDecoration", StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (depth >= 2 || factory.Target is null)
        {
            return false;
        }

        return factory.Target.GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Select(field => field.GetValue(factory.Target))
            .OfType<Delegate>()
            .Any(captured => IsMechanismFactory(captured, depth + 1));
    }
}
