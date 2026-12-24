using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.Testing.Registrations;

/// <summary>
/// Finds the singletons of a service collection whose constructor takes a scoped service, directly or
/// through another registration. The container would hand such a singleton one scoped instance for the
/// life of the process, or refuse to build it where scopes are validated. The usual fix is to take
/// <see cref="IServiceScopeFactory"/> and open a scope per call.
/// </summary>
/// <remarks>
/// Only what the registrations state is read, by the rules the container itself resolves with. A
/// registration written as a factory or an instance is not looked into, because what it uses is not
/// stated; that a factory registration is scoped is stated, so a singleton taking it is a finding.
/// Unlike the container's own validation, an open generic singleton is read too.
/// </remarks>
public static class ScopedCaptureCheck
{
    /// <summary>
    /// Finds every singleton that captures a scoped service.
    /// </summary>
    /// <param name="services">The service collection to check. It is read, never modified.</param>
    /// <returns>
    /// One line per finding, naming the singleton's implementation, the scoped service and every
    /// registration between them; empty when no singleton captures a scoped service.
    /// </returns>
    public static IReadOnlyList<string> Find(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var graph = new ConstructorGraph([.. services]);

        return
        [
            .. services
                .Where(descriptor => descriptor.Lifetime == ServiceLifetime.Singleton)
                .SelectMany(descriptor => CapturesOf(ConstructorGraph.Root(descriptor), graph))
                .Distinct(StringComparer.Ordinal),
        ];
    }

    /// <summary>Walks everything the singleton holds, nearest first, down to each scoped registration.</summary>
    private static List<string> CapturesOf(ConstructorGraph.Registration singleton, ConstructorGraph graph)
    {
        var findings = new List<string>();
        var seen = new HashSet<(ServiceDescriptor, Type?)> { (singleton.Descriptor, singleton.Implementation) };
        var pending = new Queue<(ConstructorGraph.Registration Holder, string Path)>();
        pending.Enqueue((singleton, string.Empty));

        while (pending.TryDequeue(out var current))
        {
            foreach (var held in graph.DependenciesOf(current.Holder).Where(held => seen.Add((held.Descriptor, held.Implementation))))
            {
                if (held.Descriptor.Lifetime == ServiceLifetime.Scoped)
                {
                    findings.Add($"singleton {singleton.Describe()} holds scoped {held.Describe()}{current.Path}");
                }
                else
                {
                    pending.Enqueue((held, $"{(current.Path.Length == 0 ? " through " : current.Path + " -> ")}{held.Describe()}"));
                }
            }
        }

        return findings;
    }
}
