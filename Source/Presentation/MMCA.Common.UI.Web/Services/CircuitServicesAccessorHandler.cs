using Microsoft.AspNetCore.Components.Server.Circuits;

namespace MMCA.Common.UI.Web.Services;

/// <summary>
/// Publishes the circuit's scoped service provider through <see cref="CircuitServicesAccessor"/> for
/// the length of each inbound activity. Registered once per circuit (scoped) by
/// <c>AddCommonServerTokenStorage</c>.
/// </summary>
/// <param name="services">The circuit's scoped service provider.</param>
internal sealed class CircuitServicesAccessorHandler(IServiceProvider services) : CircuitHandler
{
    /// <inheritdoc />
    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next) =>
        async context =>
        {
            CircuitServicesAccessor.Current = services;
            try
            {
                await next(context);
            }
            finally
            {
                CircuitServicesAccessor.Current = null;
            }
        };
}
