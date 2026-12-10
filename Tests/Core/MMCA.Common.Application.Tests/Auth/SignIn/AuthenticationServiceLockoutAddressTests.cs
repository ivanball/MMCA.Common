using AwesomeAssertions;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.SignIn;

/// <summary>
/// STRIDE-D-002: password sign-in hands the client's address to every lockout call, so the lockout
/// counts per account and client network instead of per account alone. A call that drops the address
/// lands in the account's shared unknown-network bucket, which is exactly the email-only lockout an
/// attacker could trip from anywhere.
/// </summary>
public sealed class AuthenticationServiceLockoutAddressTests
{
    private const string Email = "user@example.com";
    private const string ClientAddress = "198.51.100.4";
    private const UserIdentifierType UserId = 7;

    [Fact]
    public async Task LoginAsync_WithAWrongPassword_ChecksAndCountsTheLockoutForTheClientAddress()
    {
        var (harness, _) = Arrange();
        harness.PasswordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns(false);

        await harness.Sut.LoginAsync(new LoginRequest(Email, "wrong"), ipAddress: ClientAddress);

        harness.LoginProtection.Verify(x => x.CheckLockoutAsync(Email, ClientAddress, It.IsAny<CancellationToken>()), Times.Once);
        harness.LoginProtection.Verify(x => x.IncrementFailedAttemptsAsync(Email, ClientAddress, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoCallDroppedTheAddress(harness);
    }

    [Fact]
    public async Task LoginAsync_ForAnUnknownAddress_CountsTheFailureForTheClientAddress()
    {
        var (harness, _) = Arrange();
        harness.Sut.UntrackedUser = null;

        await harness.Sut.LoginAsync(new LoginRequest(Email, "pw"), ipAddress: ClientAddress);

        harness.LoginProtection.Verify(x => x.IncrementFailedAttemptsAsync(Email, ClientAddress, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoCallDroppedTheAddress(harness);
    }

    [Fact]
    public async Task LoginAsync_WithAWrongSecondFactorCode_CountsTheFailureForTheClientAddress()
    {
        var (harness, twoFactor) = Arrange();
        twoFactor
            .Setup(x => x.ChallengeAsync(UserId, "000000", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<TwoFactorOutcome>(TwoFactorErrors.TwoFactorInvalid()));

        await harness.Sut.LoginAsync(new LoginRequest(Email, "pw") { TwoFactorCode = "000000" }, ipAddress: ClientAddress);

        harness.LoginProtection.Verify(x => x.IncrementFailedAttemptsAsync(Email, ClientAddress, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoCallDroppedTheAddress(harness);
    }

    [Fact]
    public async Task LoginAsync_OnSuccess_ResetsTheLockoutForTheClientAddress()
    {
        var (harness, _) = Arrange();

        var result = await harness.Sut.LoginAsync(new LoginRequest(Email, "pw"), ipAddress: ClientAddress);

        result.IsSuccess.Should().BeTrue();
        harness.LoginProtection.Verify(x => x.ResetFailedAttemptsAsync(Email, ClientAddress, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoCallDroppedTheAddress(harness);
    }

    private static void VerifyNoCallDroppedTheAddress(SignInHarness<SignInTestUser> harness)
    {
        harness.LoginProtection.Verify(x => x.CheckLockoutAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Never);
        harness.LoginProtection.Verify(x => x.IncrementFailedAttemptsAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Never);
        harness.LoginProtection.Verify(x => x.ResetFailedAttemptsAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Never);
    }

    private static (SignInHarness<SignInTestUser> Harness, Mock<ITwoFactorAuthenticator> TwoFactor) Arrange()
    {
        var twoFactor = new Mock<ITwoFactorAuthenticator>();
        twoFactor
            .Setup(x => x.ChallengeAsync(It.IsAny<UserIdentifierType>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(TwoFactorOutcome.NotEnrolled));
        var harness = new SignInHarness<SignInTestUser>(twoFactor.Object);
        harness.Arrange(new SignInTestUser { Id = UserId });
        return (harness, twoFactor);
    }
}
