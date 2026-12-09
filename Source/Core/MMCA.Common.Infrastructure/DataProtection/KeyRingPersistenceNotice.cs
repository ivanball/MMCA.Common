using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace MMCA.Common.Infrastructure.DataProtection;

/// <summary>
/// Registers the startup notice for an unpersisted DataProtection key ring.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with extension(T) blocks, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static class KeyRingPersistenceNoticeExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Records that <paramref name="protectedData"/> is stored under the DataProtection key ring, so
        /// it is unreadable once the ring changes, and registers, once however many callers ask, a
        /// startup Warning for a host that runs outside Development with no key-ring persistence
        /// configured. The warning names every recorded feature.
        /// </summary>
        /// <param name="protectedData">What is protected, phrased for the log line (for example "two-factor secrets").</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// The framework calls it for two-factor secrets (<c>AddTwoFactorAuthentication</c>), webhook
        /// signing secrets (<c>AddWebhooks</c>) and session cookies (<c>AddServerAuthSessionCookie</c>).
        /// Call it for a feature of the host's own that keeps protected data beyond one request, such as
        /// a protected token stored in a database.
        /// </remarks>
        public IServiceCollection AddKeyRingPersistenceNotice(string protectedData)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(protectedData);

            services.AddSingleton(new KeyRingDependentFeature(protectedData));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, KeyRingPersistenceNoticeService>());
            return services;
        }
    }
}

/// <summary>One feature that needs the key ring to outlive the process.</summary>
/// <param name="Name">What the feature protects, phrased for the log line.</param>
internal sealed record KeyRingDependentFeature(string Name);
