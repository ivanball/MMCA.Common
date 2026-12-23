using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.API.Authentication;

/// <summary>
/// A challenge for one external provider that answers 404 when this host did not register the
/// provider's scheme (its client id is not configured): the same answer an unknown provider name gets,
/// where the plain challenge would throw. Checked at execution, so the action keeps its
/// <see cref="ChallengeResult"/> return type.
/// </summary>
/// <param name="scheme">The provider's authentication scheme.</param>
/// <param name="properties">The challenge's properties.</param>
internal sealed class RegisteredSchemeChallengeResult(string scheme, AuthenticationProperties properties)
    : ChallengeResult(scheme, properties)
{
    /// <inheritdoc />
    public override async Task ExecuteResultAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var schemes = context.HttpContext.RequestServices.GetRequiredService<IAuthenticationSchemeProvider>();
        if (await schemes.GetSchemeAsync(AuthenticationSchemes[0]).ConfigureAwait(false) is null)
        {
            await new NotFoundResult().ExecuteResultAsync(context).ConfigureAwait(false);
            return;
        }

        await base.ExecuteResultAsync(context).ConfigureAwait(false);
    }
}
