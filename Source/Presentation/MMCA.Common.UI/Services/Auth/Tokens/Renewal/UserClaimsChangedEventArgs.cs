namespace MMCA.Common.UI.Services.Auth.Tokens.Renewal;

/// <summary>
/// The renewed access token behind <see cref="ISessionAwareTokenStorage.UserClaimsChanged"/>. The
/// handler reads the new claims from here and not from the storage: the refresh that raised the event
/// is still completing, so a read could start or join another one.
/// </summary>
public sealed class UserClaimsChangedEventArgs : EventArgs
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UserClaimsChangedEventArgs"/> class.
    /// </summary>
    /// <param name="accessToken">The renewed access token, a readable JWT.</param>
    public UserClaimsChangedEventArgs(string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        AccessToken = accessToken;
    }

    /// <summary>Gets the renewed access token.</summary>
    public string AccessToken { get; }
}
