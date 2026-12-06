namespace MMCA.Common.Domain.Auth.Credentials;

/// <summary>
/// Public questions about an <see cref="IAuthUser"/>'s stored credential material, answered by the
/// same definition the framework's own sign-in workflow uses, so an app never keeps a second copy
/// that could drift from it.
/// </summary>
public static class AuthUserCredentialExtensions
{
    /// <summary>
    /// Determines whether the account holds a stored password: a non-empty hash AND a non-empty
    /// salt. An account created through external login (ADR-036) carries empty arrays and answers
    /// <see langword="false"/>; password sign-in never accepts such an account.
    /// </summary>
    /// <param name="user">The account.</param>
    /// <returns><see langword="true"/> when password sign-in is a path the stored material allows.</returns>
    public static bool HasStoredPassword(this IAuthUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return PasswordCredential.IsStored(user);
    }
}
