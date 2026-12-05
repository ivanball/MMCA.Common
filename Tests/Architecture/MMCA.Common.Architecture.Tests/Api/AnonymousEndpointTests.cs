using MMCA.Common.API.Controllers;
using MMCA.Common.Testing.Architecture;
using MMCA.Common.UI;

namespace MMCA.Common.Architecture.Tests.Api;

/// <summary>
/// The framework's own anonymous-endpoint gate: the only controller actions MMCA.Common ships
/// without an authorization gate are the four credential-exchange endpoints, which cannot require a
/// token because issuing one is what they do. Anything else acquiring <c>[AllowAnonymous]</c> in
/// MMCA.Common.API or MMCA.Common.UI fails here until it is added to the list above and reviewed
/// with it.
/// </summary>
public sealed class AnonymousEndpointTests : AnonymousEndpointTestsBase
{
    protected override IReadOnlyCollection<Assembly> TargetAssemblies =>
    [
        typeof(ApiControllerBase).Assembly,
        typeof(UISharedAssemblyReference).Assembly,
    ];

    protected override IReadOnlyCollection<string> AllowedAnonymousEndpoints =>
    [
        // Login, register and refresh mint or rotate the token pair, so requiring one would be
        // circular. Login and register are throttled by the auth-ip rate-limit policy instead;
        // refresh deliberately is not (ADR-019): renewal is automatic and periodic, Blazor Server
        // circuits issue it from the UI host's one IP, and the refresh token is high-entropy.
        "MMCA.Common.API.Controllers.AuthControllerBase.LoginAsync",
        "MMCA.Common.API.Controllers.AuthControllerBase.RegisterAsync",
        "MMCA.Common.API.Controllers.AuthControllerBase.RefreshAsync",
        // Token-only sign-out (UI-502): the Blazor web head posts the refresh cookie server-to-server
        // when the browser deletes its session cookies, and holds no access token it could present.
        // The refresh token is the proof, exactly as for refresh; it ends only the live session that
        // token names and always answers 204, so it reveals nothing. Not throttled, like refresh.
        "MMCA.Common.API.Controllers.AuthControllerBase.EndSessionAsync",
        // The OAuth completion code is the caller's only credential at this point: it is single-use
        // and burned on first exchange.
        "MMCA.Common.API.Controllers.OAuthControllerBase.ExchangeAsync",
        // Password recovery: the caller has lost the credential, so requiring one would be circular.
        // Both are throttled by the auth-ip policy, and forgot-password always answers 202 so it
        // reveals nothing about which addresses hold accounts.
        // The base is generic over the app command records, so its reflected FullName carries the
        // arity suffix.
        "MMCA.Common.API.Controllers.PasswordResetAuthControllerBase`2.ForgotPasswordAsync",
        "MMCA.Common.API.Controllers.PasswordResetAuthControllerBase`2.ResetPasswordAsync",
        // Email confirmation (ADR-116): the link is followed from a mail client with no session, and
        // an unconfirmed account may be unable to sign in at all when confirmation is required. Both
        // are throttled by the auth-ip policy, and send always answers 202 on a well-formed request.
        "MMCA.Common.API.Controllers.EmailConfirmationControllerBase`2.SendEmailConfirmationAsync",
        "MMCA.Common.API.Controllers.EmailConfirmationControllerBase`2.ConfirmEmailAsync",
        // Sign-in links (ADR-116): the caller is signing in, so requiring a token would be circular.
        // Both are throttled by the auth-ip policy, and send always answers 202 on a well-formed request.
        "MMCA.Common.API.Controllers.SignInLinks.SignInLinkControllerBase`2.SendSignInLinkAsync",
        "MMCA.Common.API.Controllers.SignInLinks.SignInLinkControllerBase`2.RedeemSignInLinkAsync",
        // Passkey sign-in options (ADR-139): issues a single-use challenge before any account is known; auth-ip throttled.
        "MMCA.Common.API.Controllers.Passkeys.PasskeysControllerBase.BeginSignInAsync",
        // Passkey sign-in completion (ADR-139): the signed assertion is the credential, so a token would be circular; auth-ip throttled.
        "MMCA.Common.API.Controllers.Passkeys.PasskeysControllerBase.CompleteSignInAsync",
        // Machine-client token endpoint (ADR-140): the client secret is the credential, so a token would be circular; auth-ip throttled.
        "MMCA.Common.API.Controllers.MachineClients.MachineTokenControllerBase.IssueTokenAsync",
        // The four OAuth challenge endpoints and the provider-callback completion run before any
        // local token exists, so they declare their anonymity rather than relying on the absence of
        // an attribute: the framework's fallback authorization policy would otherwise break login.
        "MMCA.Common.API.Controllers.OAuthControllerBase.GoogleLogin",
        "MMCA.Common.API.Controllers.OAuthControllerBase.GitHubLogin",
        "MMCA.Common.API.Controllers.OAuthControllerBase.AppleLogin",
        "MMCA.Common.API.Controllers.OAuthControllerBase.OidcLogin",
        "MMCA.Common.API.Controllers.OAuthControllerBase.CompleteAsync",
        // Home-realm discovery runs before sign-in to pick the OIDC provider. Throttled by the auth-ip
        // policy; it reveals which configured provider owns a domain, never whether an account exists.
        "MMCA.Common.API.Controllers.OAuthControllerBase.DiscoverOidcProvider",
        // Credential pages: a caller who has to sign in, register or recover cannot already hold a
        // token. AuthorizeRouteView reads attributes and ignores the fallback policy, so these
        // declare themselves.
        // The email-confirmation landing (ADR-116) is followed from a mail client with no session,
        // and an unconfirmed account may be unable to sign in at all when confirmation is required.
        "MMCA.Common.UI.Pages.Auth.ConfirmEmail",
        "MMCA.Common.UI.Pages.Auth.ForgotPassword",
        "MMCA.Common.UI.Pages.Auth.Login",
        "MMCA.Common.UI.Pages.Auth.OAuthComplete",
        "MMCA.Common.UI.Pages.Auth.Register",
        "MMCA.Common.UI.Pages.Auth.ResetPassword",
        // The sign-in-link landing (ADR-116) is followed from a mail client with no session.
        "MMCA.Common.UI.Pages.Auth.SignInLinks.SignInLink",
        // Landing and outcome pages: they render nothing that depends on the caller.
        "MMCA.Common.UI.Pages.Forbidden",
        "MMCA.Common.UI.Pages.Home",
        "MMCA.Common.UI.Pages.NotFound",
    ];

    // The framework holds itself to the stricter gate: every concrete controller and every routable
    // page in MMCA.Common declares its authorization decision, so none of them depends on a reader
    // noticing a missing attribute.
    protected override bool RequireExplicitAuthorizationDecision => true;

    // A floor, not an equality, at the measured count (41 controller and routable component types on
    // 2026-12-05). Removing a scanned type is a failure rather than a quietly smaller scan.
    protected override int MinimumScannedTypes => 41;
}
