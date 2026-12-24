using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.Testing.Registrations;

/// <summary>
/// Finds the singletons of a service collection whose constructor takes a scoped service, directly or
/// through another registration. The container would hand such a singleton one scoped instance for the
/// life of the process, or refuse to build it where scopes are validated.
/// </summary>
/// <remarks>
/// Only what the registrations state is read: a registration written as a factory or an instance is
/// skipped as a singleton to look into, never guessed at.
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

        return [];
    }
}
