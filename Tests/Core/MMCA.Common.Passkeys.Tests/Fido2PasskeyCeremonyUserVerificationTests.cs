using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.Passkeys;

namespace MMCA.Common.Passkeys.Tests;

/// <summary>
/// User verification on the passkey ceremonies (check C1, AUTH-1). A passkey sign-in is stamped
/// <c>mfa=passkey</c> and skips the second factor, so the ceremony must REQUIRE the authenticator's own
/// user verification (PIN, biometric): an assertion with the UV flag clear is possession only.
/// </summary>
public sealed class Fido2PasskeyCeremonyUserVerificationTests : IDisposable
{
    private readonly Fido2PasskeyCeremony _ceremony = new(Options.Create(new PasskeySettings
    {
        Enabled = true,
        RelyingPartyId = PasskeyTestHost.RelyingPartyId,
        RelyingPartyName = "Test",
        Origins = [PasskeyTestHost.Origin],
    }));

    private readonly SoftwareAuthenticator _authenticator = new(PasskeyTestHost.RelyingPartyId, PasskeyTestHost.Origin);

    public void Dispose() => _authenticator.Dispose();

    [Fact]
    public void BothCeremonies_RequestRequiredUserVerification()
    {
        var registration = JsonElement.Parse(_ceremony.CreateRegistrationOptions([1, 2, 3], "a@b.c", "A", []));
        var signIn = JsonElement.Parse(_ceremony.CreateSignInOptions());

        registration.GetProperty("authenticatorSelection").GetProperty("userVerification").GetString()
            .Should().Be("required");
        signIn.GetProperty("userVerification").GetString().Should().Be("required");
    }

    // The C1 evidence: under the old Preferred option the library ACCEPTS a user-presence-only
    // assertion, so Preferred let a tapped security key with no PIN satisfy the second factor.
    [Fact]
    public async Task LibraryUnderPreferred_AcceptsAUserPresenceOnlyAssertion()
    {
        var key = await RegisterAsync();
        var options = WithUserVerification(_ceremony.CreateSignInOptions(), "preferred");
        var assertion = _authenticator.CreateAssertion(JsonElement.Parse(options), 1, userVerified: false);

        var result = await _ceremony.VerifyAssertionAsync(options, assertion, key, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue("Fido2 enforces the UV flag only when the stored options say required");
    }

    [Fact]
    public async Task SignIn_WithAUserPresenceOnlyAssertion_IsRefused()
    {
        var key = await RegisterAsync();
        var options = _ceremony.CreateSignInOptions();
        var assertion = _authenticator.CreateAssertion(JsonElement.Parse(options), 1, userVerified: false);

        var result = await _ceremony.VerifyAssertionAsync(options, assertion, key, TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(PasskeyErrors.AssertionFailedCode);
    }

    [Fact]
    public async Task SignIn_WithAUserVerifiedAssertion_Succeeds()
    {
        var key = await RegisterAsync();
        var options = _ceremony.CreateSignInOptions();
        var assertion = _authenticator.CreateAssertion(JsonElement.Parse(options), 1);

        var result = await _ceremony.VerifyAssertionAsync(options, assertion, key, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(1u);
    }

    [Fact]
    public async Task Registration_WithAUserPresenceOnlyAttestation_IsRefused()
    {
        var options = _ceremony.CreateRegistrationOptions([1, 2, 3], "a@b.c", "A", []);
        var attestation = _authenticator.CreateAttestation(JsonElement.Parse(options), userVerified: false);

        var result = await _ceremony.VerifyRegistrationAsync(
            options, attestation, (_, _) => Task.FromResult(true), TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(PasskeyErrors.RegistrationFailedCode);
    }

    private async Task<PasskeyStoredKey> RegisterAsync()
    {
        var options = _ceremony.CreateRegistrationOptions([1, 2, 3], "a@b.c", "A", []);
        var attestation = _authenticator.CreateAttestation(JsonElement.Parse(options));
        var registered = await _ceremony.VerifyRegistrationAsync(
            options, attestation, (_, _) => Task.FromResult(true), TestContext.Current.CancellationToken);
        registered.IsSuccess.Should().BeTrue();
        return new PasskeyStoredKey(registered.Value!.PublicKey, registered.Value.SignCount, _authenticator.UserHandle);
    }

    private static string WithUserVerification(string optionsJson, string value)
    {
        var node = JsonNode.Parse(optionsJson)!.AsObject();
        node["userVerification"] = value;
        return node.ToJsonString();
    }
}
