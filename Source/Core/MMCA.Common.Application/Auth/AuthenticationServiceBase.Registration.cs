using System.Globalization;
using MMCA.Common.Application.Auth.Legal;
using MMCA.Common.Application.Extensions;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.Globalization;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Auth;

/// <content>
/// Registration: the <see cref="RegisterAsync"/> workflow, its culture seeding and its conflict result.
/// </content>
public abstract partial class AuthenticationServiceBase<TUser>
{
    /// <inheritdoc />
    public async Task<Result<AuthenticationResponse>> RegisterAsync(
        RegisterRequest request,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        var validationResult = await validators.Register.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!validationResult.IsValid)
        {
            return Result.Failure<AuthenticationResponse>(validationResult.ToErrors(nameof(RegisterAsync)));
        }

        // Terms of Service: only when the host configured a current version. The client sends a
        // plain flag (the anonymous register page cannot read the version); CreateUser stamps the
        // configured version through CurrentTermsVersion.
        if (CurrentTermsVersion is not null && !request.AcceptedTerms)
        {
            return Result.Failure<AuthenticationResponse>(LegalAcceptanceErrors.TermsNotAccepted(nameof(RegisterAsync)));
        }

        // ADR-029 / BR-213: IP-based registration rate limiting.
        var rateLimitResult = await loginProtection.CheckRegistrationRateLimitAsync(ipAddress, cancellationToken).ConfigureAwait(false);
        if (rateLimitResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(rateLimitResult.Errors);
        }

        var registerEmail = Email.Create(request.Email).Value;
        var emailExists = await EmailExistsAsync(registerEmail, cancellationToken).ConfigureAwait(false);
        if (emailExists)
        {
            return EmailAlreadyExistsFailure();
        }

        var (hash, salt) = passwordHasher.HashPassword(request.Password);
        var userResult = CreateUser(request, hash, salt);
        if (!userResult.TryGetValue(out var user))
        {
            return Result.Failure<AuthenticationResponse>(userResult.Errors);
        }

        var cultureResult = SeedRegistrationCulture(user);
        if (cultureResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(cultureResult.Errors);
        }

        await Repository.AddAsync(user, cancellationToken).ConfigureAwait(false);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Do not catch general exception types: the persistence exception is not visible from this layer (see below)
        catch (Exception)
#pragma warning restore CA1031
        {
            // The email lookup above is a check-then-act: two concurrent registrations for the same
            // address both pass it, and the loser only fails here, on the insert. Every consumer
            // puts a unique index on Email (filtered on IsDeleted, so only live accounts collide), so this
            // save is where the race actually surfaces, and without this catch it surfaces as a
            // generic 500 instead of the 409 a serialized pair of requests would have produced.
            //
            // The catch is deliberately broad: Application has no EF Core dependency (by layer
            // rule), so DbUpdateException is not a type this file can name. The re-check is what
            // narrows it. If the address exists now, the concurrent registration is the cause and
            // the caller gets the same conflict the serial path returns; anything else rethrows
            // untouched, so a genuine persistence fault still reaches the exception middleware.
            //
            // CancellationToken.None: the re-check has to run even when the caller's token is what
            // aborted the save, otherwise a cancelled save could never be classified.
            if (await EmailExistsAsync(registerEmail, CancellationToken.None).ConfigureAwait(false))
            {
                return EmailAlreadyExistsFailure();
            }

            throw;
        }

        // Post-commit hook: publish the app's registration side-effect (integration event) and/or
        // re-fetch so the first token can carry an id written post-commit by a domain-event handler.
        var tokenUser = await OnUserRegisteredAsync(user, cancellationToken).ConfigureAwait(false);

        // BR-213: count this registration against the caller's IP.
        await loginProtection.IncrementRegistrationCountAsync(ipAddress, cancellationToken).ConfigureAwait(false);

        // Registration opens no session exactly when sign-in would refuse the new account: the same
        // virtual gate decides both, so a subclass override of it moves them together. The account
        // exists and the result is a success; the app sends the confirmation mail as it already does.
        if (CheckEmailConfirmed(tokenUser).IsFailure)
        {
            return Result.Success(RegistrationOutcome.ConfirmationPending);
        }

        // The session is opened AFTER the user save because it carries the user id, which a
        // store-generated key only has once the insert has run.
        return await IssueTokensCoreAsync(tokenUser, multiFactorMethod: null, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gives a new account with no stored language the language the registration request was made
    /// in (ADR-027). The confirmation email is composed later by an internal command, outside this
    /// request, in the recipient's STORED culture; without one it falls back to the default, so a user
    /// who registered from the Spanish UI would get the email in English. A user that does not implement
    /// <see cref="IUserPreferences"/>, or whose <c>CreateUser</c> already set a culture, is left as is.
    /// </summary>
    private static Result SeedRegistrationCulture(TUser user)
    {
        if (user is not IUserPreferences preferences || preferences.PreferredCulture is not null || RequestCulture() is not { } culture)
        {
            return Result.Success();
        }

        return preferences.UpdatePreferences(culture, preferences.PreferredTheme);
    }

    /// <summary>
    /// The request's UI culture (set by request localization from the caller's culture cookie or
    /// Accept-Language), resolved to the closest supported culture, or null when there is nothing worth
    /// storing: the invariant culture, the pseudo-locale (a test aid, never a stored preference), or a
    /// culture that resolves to the default, which an email without a stored culture already speaks.
    /// The default stays unstored so an account that never chose a language reads as having no preference.
    /// </summary>
    private static string? RequestCulture()
    {
        var name = CultureInfo.CurrentUICulture.Name;
        if (string.IsNullOrEmpty(name) || SupportedCultures.IsPseudoLocale(name))
        {
            return null;
        }

        var resolved = SupportedCultures.ResolveClosest(name);
        return string.Equals(resolved, SupportedCultures.Default, StringComparison.Ordinal) ? null : resolved;
    }

    /// <summary>
    /// The registration conflict, returned both by the up-front email check and by the
    /// unique-index race recovery in <see cref="RegisterAsync"/> so the two paths are
    /// indistinguishable to the caller.
    /// </summary>
    private static Result<AuthenticationResponse> EmailAlreadyExistsFailure() =>
        Result.Failure<AuthenticationResponse>(
            Error.Conflict(AuthErrorCodes.EmailAlreadyExists, "An account with this email already exists.", nameof(RegisterAsync)));
}
