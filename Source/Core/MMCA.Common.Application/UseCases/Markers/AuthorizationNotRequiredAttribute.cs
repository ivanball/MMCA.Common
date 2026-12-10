namespace MMCA.Common.Application.UseCases.Markers;

/// <summary>
/// Declares a command or query deliberately open: it runs for any caller the hop admits, because it
/// implements no <see cref="IRequiresPermission"/> (STRIDE-E-001). The authorization decorators gate
/// only <see cref="IRequiresPermission"/> requests, so a request with neither runs for anyone, whatever
/// hop reaches it (an HTTP endpoint, a gRPC service, an integration event handler, an internal command).
/// This attribute records that the openness was chosen, and why.
/// </summary>
/// <remarks>
/// Changes nothing at run time. <c>RequestAuthorizationDeclarationTestsBase</c> (MMCA.Common.Testing.Architecture)
/// reads it: a repo that adopts that test fails its build on any concrete request that neither implements
/// <see cref="IRequiresPermission"/> nor carries this attribute with a reason.
/// </remarks>
/// <param name="reason">Why the request needs no permission, for the reviewer (for example "anonymous
/// sign-up; rate limited at the endpoint" or "scheduled by the system with no user; the scheduling
/// path is authorized").</param>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class AuthorizationNotRequiredAttribute(string reason) : Attribute
{
    /// <summary>Gets why the request needs no permission.</summary>
    public string Reason { get; } = reason;
}
