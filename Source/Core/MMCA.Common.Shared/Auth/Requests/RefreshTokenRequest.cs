namespace MMCA.Common.Shared.Auth.Requests;

/// <summary>
/// Request payload for obtaining a new access token using a refresh token.
/// The expired access token is included so the server can extract claims without re-authentication.
/// </summary>
/// <param name="AccessToken">The expired (or about-to-expire) JWT access token.</param>
/// <param name="RefreshToken">The opaque refresh token issued during login.</param>
public readonly record struct RefreshTokenRequest(
    string AccessToken,
    string RefreshToken);

/// <summary>
/// Request payload for <c>POST auth/session/end</c>: ends the one live session a refresh token names,
/// with the token as the only proof. It carries only what that endpoint reads. Declared here, beside
/// <see cref="RefreshTokenRequest"/>, because this folder is at its width cap.
/// </summary>
/// <param name="RefreshToken">The opaque refresh token of the session to end.</param>
public sealed record EndSessionRequest(string RefreshToken);
