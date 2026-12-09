using Microsoft.Extensions.Configuration;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace MMCA.Common.Gateway.Transforms;

/// <summary>
/// Removes the tenant header from every proxied request, so a tenant a client named itself never
/// reaches a service behind the gateway.
/// <para>
/// A service that sets <c>Tenancy:TrustTenantHeader</c> resolves its tenant from this header, and that
/// setting is only safe where every request has passed a gateway or a server-side client that sets the
/// header itself. This gateway sets no tenant header, so without the removal a caller with no tenant
/// claim, or any caller of an anonymous endpoint, could pick another tenant by sending one. Removing
/// it here keeps the header's only writers on the trusted side of the gateway.
/// </para>
/// <para>
/// The header name comes from the <c>Tenancy</c> section the services bind (<c>Tenancy:HeaderName</c>),
/// read here by name because this package takes no reference to the one that defines it; an absent
/// value falls back to the same default, <c>X-Tenant-Id</c>. A deployment whose own trusted edge sets
/// the header in front of this gateway opts out with <see cref="GatewaySettings.ForwardTenantHeader"/>.
/// </para>
/// </summary>
/// <param name="configuration">The application configuration; <see langword="null"/> uses the default name.</param>
internal sealed class GatewayTenantHeaderTransformProvider(IConfiguration? configuration = null) : ITransformProvider
{
    /// <summary>The services' tenancy configuration section (<c>TenancySettings.SectionName</c>).</summary>
    internal const string TenancySectionName = "Tenancy";

    /// <summary>The services' default tenant header name (<c>TenancySettings.HeaderName</c>).</summary>
    internal const string DefaultTenantHeaderName = "X-Tenant-Id";

    private readonly string _headerName = ResolveHeaderName(configuration);

    /// <summary>No route-level validation: the transform takes no route parameters.</summary>
    /// <param name="context">The route validation context.</param>
    public void ValidateRoute(TransformRouteValidationContext context)
    {
        // Intentionally empty: applied to every route unconditionally, reading nothing from the
        // route's own transform list.
    }

    /// <summary>No cluster-level validation, for the same reason as <see cref="ValidateRoute"/>.</summary>
    /// <param name="context">The cluster validation context.</param>
    public void ValidateCluster(TransformClusterValidationContext context)
    {
        // Intentionally empty. See ValidateRoute.
    }

    /// <summary>Adds the header-removing request transform to every route.</summary>
    /// <param name="context">The transform builder context for one route.</param>
    public void Apply(TransformBuilderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var headerName = _headerName;
        context.AddRequestTransform(transformContext =>
        {
            transformContext.ProxyRequest.Headers.Remove(headerName);
            return ValueTask.CompletedTask;
        });
    }

    private static string ResolveHeaderName(IConfiguration? configuration)
    {
        var configured = configuration?.GetSection(TenancySectionName)["HeaderName"];
        return string.IsNullOrWhiteSpace(configured) ? DefaultTenantHeaderName : configured.Trim();
    }
}
