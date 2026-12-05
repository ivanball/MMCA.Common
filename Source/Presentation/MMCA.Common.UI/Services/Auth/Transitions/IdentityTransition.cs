namespace MMCA.Common.UI.Services.Auth.Transitions;

/// <summary>
/// A DEFINITIVE change of who the shell is signed in as, the only moments
/// <see cref="IIdentityTransitionParticipant"/>s run. An observed anonymous state is deliberately not
/// one of them: an access token that expires while the device is offline also reads as anonymous,
/// and a wipe there would delete offline data exactly when it is needed.
/// </summary>
public enum IdentityTransition
{
    /// <summary>
    /// A sign-in completed (password, sign-in link, passkey, OAuth exchange, registration). A sign-out
    /// does not always precede it: a session revoked while a WASM tab was not running ends without
    /// <see cref="SessionEnded"/>, so a different account can sign in over the previous one's state.
    /// </summary>
    SignedIn,

    /// <summary>The user signed out on this device (Logout, Sign out everywhere, an unrefreshable session).</summary>
    SignedOut,

    /// <summary>
    /// The server ended the session this device held (revoked from another device, or the account
    /// deleted). Raised from the token storage, which on MAUI runs off the renderer's thread.
    /// </summary>
    SessionEnded,
}
