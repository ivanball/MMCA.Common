using AwesomeAssertions;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Responses;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.SignIn;

/// <summary>
/// The issuance an external sign-in mints through, given a second-factor code: it runs the lockout check
/// and the failure counting of a password sign-in, and the token names the factor that verified. Without a
/// code it does what it always did (<see cref="AuthenticationServiceSecondFactorIssuanceTests"/>).
/// </summary>
public sealed class AuthenticationServiceExternalSecondFactorCodeTests
{
    private const UserIdentifierType UserId = 52;
    private const string Email = "user@example.com";

    // The address SignInExternallyAsync signs in from.
    private const string ClientAddress = "10.0.0.9";

    private const string TotpCode = "123456";
    private const string RecoveryCode = "ABCD-EFGH";
    private const string WrongCode = "000000";

    [Theory]
    [InlineData(TotpCode, AuthClaimTypes.MultiFactorMethodTotp)]
    [InlineData(RecoveryCode, AuthClaimTypes.MultiFactorMethodRecoveryCode)]
    public async Task TheRightCode_SignsIn_AndTheTokenNamesTheFactor(string code, string expectedMethod)
    {
        var (harness, _, user) = Arrange();

        var result = await harness.Sut.SignInExternallyAsync(user, code);

        result.IsSuccess.Should().BeTrue();
        harness.Sessions.Sessions.Should().ContainSingle().Which.UserId.Should().Be(UserId);
        harness.Sut.LastContext!.MultiFactorMethod.Should().Be(expectedMethod);
    }

    [Fact]
    public async Task TheRightCode_OpensASessionThatRecordsTheCallersAddressAndUserAgent()
    {
        var (harness, _, user) = Arrange();

        await harness.Sut.SignInExternallyAsync(user, TotpCode);

        var session = harness.Sessions.Sessions.Should().ContainSingle().Subject;
        session.IpAddress.Should().Be(ClientAddress);
        session.UserAgent.Should().Be("external-agent");
    }

    [Fact]
    public async Task TheRightCode_ClearsTheFailuresCountedBefore()
    {
        var (harness, _, user) = Arrange();

        await harness.Sut.SignInExternallyAsync(user, TotpCode);

        harness.LoginProtection.Verify(x => x.ResetFailedAttemptsAsync(Email, ClientAddress, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AWrongCode_IsRefused_AndCountedAgainstTheAccount()
    {
        var (harness, _, user) = Arrange();

        var result = await harness.Sut.SignInExternallyAsync(user, WrongCode);

        AssertRefused(result, TwoFactorErrors.TwoFactorInvalidCode);
        harness.LoginProtection.Verify(x => x.IncrementFailedAttemptsAsync(Email, ClientAddress, It.IsAny<CancellationToken>()), Times.Once);
        harness.LoginProtection.Verify(x => x.ResetFailedAttemptsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.Sessions.Sessions.Should().BeEmpty();
    }

    [Fact]
    public async Task ALockedAccount_IsRefused_EvenWithTheRightCode_WhichIsNotSpent()
    {
        var (harness, twoFactor, user) = Arrange();
        harness.LoginProtection
            .Setup(x => x.CheckLockoutAsync(Email, ClientAddress, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(LockedOut()));

        var result = await harness.Sut.SignInExternallyAsync(user, RecoveryCode);

        AssertRefused(result, "Auth.TooManyAttempts");
        harness.Sessions.Sessions.Should().BeEmpty();
        twoFactor.Verify(
            x => x.ChallengeAsync(It.IsAny<UserIdentifierType>(), RecoveryCode, It.IsAny<CancellationToken>()),
            Times.Never,
            "a single-use recovery code must survive a refusal that never looked at it");
    }

    [Fact]
    public async Task WrongCodesUpToTheLimit_LockTheAccount_AndTheRightCodeIsThenRefused()
    {
        const int limit = 3;
        var (harness, _, user) = Arrange();
        var failures = 0;
        harness.LoginProtection
            .Setup(x => x.IncrementFailedAttemptsAsync(Email, ClientAddress, It.IsAny<CancellationToken>()))
            .Callback(() => failures++)
            .Returns(Task.CompletedTask);
        harness.LoginProtection
            .Setup(x => x.CheckLockoutAsync(Email, ClientAddress, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => failures >= limit ? Result.Failure(LockedOut()) : Result.Success());

        for (var i = 0; i < limit; i++)
        {
            AssertRefused(await harness.Sut.SignInExternallyAsync(user, WrongCode), TwoFactorErrors.TwoFactorInvalidCode);
        }

        AssertRefused(await harness.Sut.SignInExternallyAsync(user, TotpCode), "Auth.TooManyAttempts");
        harness.Sessions.Sessions.Should().BeEmpty();
    }

    [Fact]
    public async Task ARecoveryCode_SignsInOnce()
    {
        var (harness, _, user) = Arrange();

        var first = await harness.Sut.SignInExternallyAsync(user, RecoveryCode);
        var second = await harness.Sut.SignInExternallyAsync(user, RecoveryCode);

        first.IsSuccess.Should().BeTrue();
        AssertRefused(second, TwoFactorErrors.TwoFactorInvalidCode);
        harness.Sessions.Sessions.Should().ContainSingle();
        harness.LoginProtection.Verify(x => x.IncrementFailedAttemptsAsync(Email, ClientAddress, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARightCodeThatCouldNotBeSpent_IsRefused_ButIsNoFailedAttempt()
    {
        var (harness, twoFactor, user) = Arrange();
        twoFactor
            .Setup(x => x.ChallengeAsync(UserId, RecoveryCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<TwoFactorOutcome>(Error.Conflict("Test.StoreFailed", "The code could not be spent.")));

        var result = await harness.Sut.SignInExternallyAsync(user, RecoveryCode);

        AssertRefused(result, "Test.StoreFailed");
        harness.Sessions.Sessions.Should().BeEmpty();
        VerifyNothingCounted(harness);
    }

    [Fact]
    public async Task ACodeForAnAccountWithoutASecondFactor_DoesNotClearItsCountedFailures()
    {
        var (harness, twoFactor, user) = Arrange();
        ArrangeNotEnrolled(twoFactor);

        await harness.Sut.SignInExternallyAsync(user, TotpCode);

        // Any typed text would do, so it must not wipe the count of someone guessing the password.
        harness.LoginProtection.Verify(
            x => x.ResetFailedAttemptsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // == Controls: these hold before and after ==
    [Fact]
    public async Task Control_WithoutASecondFactor_TheSessionRecordsTheCallersAddressAndUserAgent()
    {
        var (harness, twoFactor, user) = Arrange();
        ArrangeNotEnrolled(twoFactor);

        await harness.Sut.SignInExternallyAsync(user);

        var session = harness.Sessions.Sessions.Should().ContainSingle().Subject;
        session.IpAddress.Should().Be(ClientAddress);
        session.UserAgent.Should().Be("external-agent");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Control_NoCode_AsksForOne_AndIsNoFailedAttempt(string? noCode)
    {
        var (harness, _, user) = Arrange();

        var result = await harness.Sut.SignInExternallyAsync(user, noCode);

        AssertRefused(result, TwoFactorErrors.TwoFactorRequiredCode);
        harness.Sessions.Sessions.Should().BeEmpty();
        VerifyNothingCounted(harness);
    }

    [Fact]
    public async Task Control_AnAccountThatNeverEnrolled_IsNotHeldUpByAPasswordLockout()
    {
        var (harness, twoFactor, user) = Arrange();
        ArrangeNotEnrolled(twoFactor);
        harness.LoginProtection
            .Setup(x => x.CheckLockoutAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(LockedOut()));

        var result = await harness.Sut.SignInExternallyAsync(user);

        result.IsSuccess.Should().BeTrue("without a code nothing can be guessed, so the lockout is not consulted");
    }

    [Fact]
    public async Task Control_ASecondFactorTurnedOffBetweenTheTwoCalls_SignsIn_WithNoFactorOnTheToken()
    {
        var (harness, twoFactor, user) = Arrange();
        ArrangeNotEnrolled(twoFactor);

        var result = await harness.Sut.SignInExternallyAsync(user, TotpCode);

        result.IsSuccess.Should().BeTrue();
        harness.Sut.LastContext!.MultiFactorMethod.Should().BeNull();
    }

    private static Error LockedOut() =>
        Error.TooManyRequests("Auth.TooManyAttempts", "Too many failed login attempts. Please try again later.");

    private static void AssertRefused(Result<AuthenticationResponse> result, string code)
    {
        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(code);
    }

    private static void VerifyNothingCounted(SignInHarness<SignInTestUser> harness) =>
        harness.LoginProtection.Verify(
            x => x.IncrementFailedAttemptsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

    private static void ArrangeNotEnrolled(Mock<ITwoFactorAuthenticator> twoFactor) =>
        twoFactor
            .Setup(x => x.ChallengeAsync(UserId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(TwoFactorOutcome.NotEnrolled));

    // An enrolled account answering the way the shipped authenticator does: no code asks for one, the
    // time-based code verifies, the recovery code verifies until it is spent, anything else is wrong.
    private static (SignInHarness<SignInTestUser> Harness, Mock<ITwoFactorAuthenticator> TwoFactor, SignInTestUser User) Arrange()
    {
        var spent = false;
        var twoFactor = new Mock<ITwoFactorAuthenticator>();
        twoFactor
            .Setup(x => x.ChallengeAsync(UserId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserIdentifierType _, string? code, CancellationToken _) =>
            {
                if (string.IsNullOrWhiteSpace(code))
                {
                    return Result.Failure<TwoFactorOutcome>(TwoFactorErrors.TwoFactorRequired());
                }

                if (code == TotpCode)
                {
                    return Result.Success(TwoFactorOutcome.VerifiedTotp);
                }

                if (code != RecoveryCode || spent)
                {
                    return Result.Failure<TwoFactorOutcome>(TwoFactorErrors.TwoFactorInvalid());
                }

                spent = true;
                return Result.Success(TwoFactorOutcome.VerifiedRecoveryCode);
            });

        var harness = new SignInHarness<SignInTestUser>(twoFactor.Object);
        var user = new SignInTestUser { Id = UserId };
        harness.Arrange(user);
        return (harness, twoFactor, user);
    }
}
