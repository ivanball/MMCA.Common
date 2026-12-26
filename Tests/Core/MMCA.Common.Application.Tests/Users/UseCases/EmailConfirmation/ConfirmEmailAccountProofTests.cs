using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Users.UseCases.EmailConfirmation;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.DomainEvents;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.ValueObjects.Contact;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Users.UseCases.EmailConfirmation;

/// <summary>
/// Security fix 2026-12-03 item A1, from its acceptance criteria: the email-confirmation link proves the
/// mailbox, not the account. For an unconfirmed account that holds a password the token alone confirms
/// nothing and changes nothing (the token stays redeemable); the current password, a new password that
/// claims the account, or a request signed in as the account completes it. The handler runs over the
/// framework's own <see cref="AccountClaimService"/>, the shared in-memory refresh-session store and the
/// real <see cref="AuthSessionIssuer"/> (to prove a prior refresh token stops rotating), with honest
/// in-memory stand-ins for the hasher, the lockout counter, the token store and the two-factor store.
/// The aggregate raises a stand-in for the app's <c>UserEmailVerified</c> event from its confirm
/// transition, so the event count is the count of transitions the handler applied.
/// </summary>
public sealed class ConfirmEmailAccountProofTests
{
    private const string Address = "owner@example.com";
    private const string Token = "confirm-token";
    private const string OldPassword = "Registrant-Pass1!";
    private const string NewPassword = "Owner-Claimed-Pass2!";
    private const string PriorRefreshToken = "prior-refresh-token";
    private const UserIdentifierType AccountId = 77;
    private const UserIdentifierType OtherAccountId = 78;

    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly Sha256PasswordHasher _hasher = new();
    private readonly CountingLoginProtection _lockout = new(maxFailedAttempts: 5);
    private readonly SingleUseTokenStore _tokens = new();
    private readonly InMemoryRefreshSessionStore _sessions = new();
    private readonly RecordingTwoFactorStore _twoFactor = new();
    private readonly Mock<ICurrentUserService> _currentUser = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly ProofUser _user;

    public ConfirmEmailAccountProofTests()
    {
        var (hash, salt) = _hasher.HashPassword(OldPassword);
        _user = new ProofUser { Id = AccountId, PasswordHash = hash, PasswordSalt = salt };

        var repository = new Mock<IRepository<ProofUser, UserIdentifierType>>();
        repository.Setup(x => x.GetByIdAsync(AccountId, It.IsAny<CancellationToken>())).ReturnsAsync(() => _user);
        _unitOfWork.Setup(x => x.GetRepository<ProofUser, UserIdentifierType>()).Returns(repository.Object);
        _unitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        _tokens.Issue(Address, Token, AccountId);
        _sessions.SeedLive(AccountId, PriorRefreshToken, Now.UtcDateTime.AddHours(-1), Now.UtcDateTime.AddDays(6));
        _twoFactor.SeedEnabled("totp-secret", ["recovery-hash"]);
    }

    // -- Token only, anonymous: refused with the stable code, nothing changed, token still redeemable --
    [Fact]
    public async Task TokenOnly_Anonymous_OnAPasswordAccount_ReturnsThePasswordRequiredCode()
    {
        Result result = await CreateSut().HandleAsync(Command(new ConfirmEmailRequest(Address, Token)));

        result.IsFailure.Should().BeTrue("the link alone must not hand a password account to its registrant");
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(
            AuthErrorCodes.EmailConfirmationPasswordRequired,
            "the page keys its password form on one stable code");
        AuthErrorCodes.EmailConfirmationPasswordRequired.Should().Be(EmailConfirmationErrors.PasswordRequiredCode);
        EmailConfirmationErrors.PasswordRequiredCode.Should().NotBe(
            EmailConfirmationErrors.InvalidTokenCode,
            "the refusal must be distinct from a bad link");
    }

    [Fact]
    public async Task TokenOnly_Anonymous_OnAPasswordAccount_ChangesNothing()
    {
        var hashBefore = _user.PasswordHash.ToArray();
        var saltBefore = _user.PasswordSalt.ToArray();

        await CreateSut().HandleAsync(Command(new ConfirmEmailRequest(Address, Token)));

        _user.IsEmailConfirmed.Should().BeFalse();
        _user.PasswordHash.Should().Equal(hashBefore);
        _user.PasswordSalt.Should().Equal(saltBefore);
        _user.VerifiedEvents.Should().Be(0);
        _unitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        _tokens.ConsumeCalls.Should().Be(0, "the token must not be spent by a refused request");
        _lockout.FailedAttempts(Address).Should().Be(0, "no password was offered, so no attempt is counted");
        _twoFactor.State!.IsTwoFactorEnabled.Should().BeTrue("the second factor is untouched");
        _sessions.Sessions.Should().OnlyContain(s => !s.IsRevoked, "no session is revoked");
        (await RotatePriorRefreshTokenAsync()).IsSuccess.Should().BeTrue("the account's existing sign-in keeps working");
    }

    [Fact]
    public async Task TokenOnly_Anonymous_LeavesTheTokenValid_SoAFollowUpWithTheCurrentPasswordConfirms()
    {
        var sut = CreateSut();
        Result refused = await sut.HandleAsync(Command(new ConfirmEmailRequest(Address, Token)));
        refused.IsFailure.Should().BeTrue();

        _tokens.IsRedeemable(Address, Token).Should().BeTrue("a refused request leaves the token in place");
        Result followUp = await sut.HandleAsync(Command(new ConfirmEmailRequest(Address, Token) { CurrentPassword = OldPassword }));

        followUp.IsSuccess.Should().BeTrue("the same token completes once the caller proves the account");
        _user.IsEmailConfirmed.Should().BeTrue();
    }

    // -- A user type with a password nobody can change: a new password claims nothing --
    [Fact]
    public async Task NewPassword_OnAUserTypeThatCannotChangeItsPassword_AsksForTheCurrentOne_AndKeepsTheToken()
    {
        var (hash, salt) = _hasher.HashPassword(OldPassword);
        var user = new FixedPasswordUser { Id = AccountId, PasswordHash = hash, PasswordSalt = salt };
        var repository = new Mock<IRepository<FixedPasswordUser, UserIdentifierType>>();
        repository.Setup(x => x.GetByIdAsync(AccountId, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        _unitOfWork.Setup(x => x.GetRepository<FixedPasswordUser, UserIdentifierType>()).Returns(repository.Object);
        var sut = new FixedPasswordConfirmEmailHandler(
            _unitOfWork.Object,
            _tokens,
            _currentUser.Object,
            new AccountClaimService(_hasher, _lockout, _sessions, _twoFactor, _clock));

        Result result = await sut.HandleAsync(Command(new ConfirmEmailRequest(Address, Token) { NewPassword = NewPassword }));

        result.Errors.Should().ContainSingle().Which.Code.Should().Be(AuthErrorCodes.EmailConfirmationPasswordRequired);
        user.IsEmailConfirmed.Should().BeFalse();
        _tokens.IsRedeemable(Address, Token).Should().BeTrue("the caller can still complete with the current password");
        _sessions.Sessions.Should().OnlyContain(s => !s.IsRevoked, "nothing was claimed, so nobody is signed out");
        _unitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // -- (b) correct current password --
    [Fact]
    public async Task CorrectCurrentPassword_ConfirmsAndLeavesThePasswordUnchanged()
    {
        var hashBefore = _user.PasswordHash.ToArray();
        var saltBefore = _user.PasswordSalt.ToArray();

        Result result = await CreateSut().HandleAsync(
            Command(new ConfirmEmailRequest(Address, Token) { CurrentPassword = OldPassword }));

        result.IsSuccess.Should().BeTrue();
        _user.IsEmailConfirmed.Should().BeTrue();
        _user.PasswordHash.Should().Equal(hashBefore, "proving the password does not change it");
        _user.PasswordSalt.Should().Equal(saltBefore);
        _hasher.VerifyPassword(OldPassword, _user.PasswordHash, _user.PasswordSalt).Should().BeTrue();
        _tokens.IsRedeemable(Address, Token).Should().BeFalse("a completed confirmation spends the token");
        _unitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        (await RotatePriorRefreshTokenAsync()).IsSuccess.Should().BeTrue("proving the password signs nobody out");
        _twoFactor.State!.IsTwoFactorEnabled.Should().BeTrue("proving the password keeps the second factor");
    }

    // -- (b) wrong current password --
    [Fact]
    public async Task WrongCurrentPassword_IsRefusedAndRecordsAFailedAttempt()
    {
        Result result = await CreateSut().HandleAsync(
            Command(new ConfirmEmailRequest(Address, Token) { CurrentPassword = "not-the-password" }));

        result.IsFailure.Should().BeTrue();
        _lockout.FailedAttempts(Address).Should().Be(1, "a wrong password counts as a failed attempt, as a sign-in does");
        _user.IsEmailConfirmed.Should().BeFalse();
        _user.VerifiedEvents.Should().Be(0);
        _unitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        _tokens.IsRedeemable(Address, Token).Should().BeTrue("a refused request leaves the token in place");
    }

    [Fact]
    public async Task WrongCurrentPassword_RepeatedToTheLimit_LocksTheAccountForTheRightPasswordToo()
    {
        var sut = CreateSut();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            (await sut.HandleAsync(Command(new ConfirmEmailRequest(Address, Token) { CurrentPassword = "guess" })))
                .IsFailure.Should().BeTrue();
        }

        Result withTheRightPassword = await sut.HandleAsync(
            Command(new ConfirmEmailRequest(Address, Token) { CurrentPassword = OldPassword }));

        withTheRightPassword.IsFailure.Should().BeTrue("the sign-in lockout applies to the current-password proof");
        withTheRightPassword.Errors.Should().Contain(e => e.Type == ErrorType.TooManyRequests);
        _user.IsEmailConfirmed.Should().BeFalse();
    }

    [Fact]
    public async Task CorrectCurrentPassword_ClearsEarlierFailedAttempts()
    {
        var sut = CreateSut();
        await sut.HandleAsync(Command(new ConfirmEmailRequest(Address, Token) { CurrentPassword = "guess" }));
        _lockout.FailedAttempts(Address).Should().Be(1);

        await sut.HandleAsync(Command(new ConfirmEmailRequest(Address, Token) { CurrentPassword = OldPassword }));

        _lockout.FailedAttempts(Address).Should().Be(0, "a proved password ends the failure run, as a sign-in does");
    }

    // -- (c) new password: the mailbox owner claims the account --
    [Fact]
    public async Task NewPassword_ConfirmsTheAccount()
    {
        Result result = await CreateSut().HandleAsync(
            Command(new ConfirmEmailRequest(Address, Token) { NewPassword = NewPassword }));

        result.IsSuccess.Should().BeTrue();
        _user.IsEmailConfirmed.Should().BeTrue();
        _tokens.IsRedeemable(Address, Token).Should().BeFalse();
        _unitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NewPassword_TheOldPasswordFailsAndTheNewOneWorks()
    {
        await CreateSut().HandleAsync(Command(new ConfirmEmailRequest(Address, Token) { NewPassword = NewPassword }));

        _hasher.VerifyPassword(OldPassword, _user.PasswordHash, _user.PasswordSalt).Should().BeFalse(
            "the registrant's password must stop working");
        _hasher.VerifyPassword(NewPassword, _user.PasswordHash, _user.PasswordSalt).Should().BeTrue(
            "the owner's new password is the account's password");
    }

    [Fact]
    public async Task NewPassword_PriorRefreshTokensAreRejected()
    {
        var otherAccountsSession = _sessions.SeedLive(
            OtherAccountId, "other-account-refresh", Now.UtcDateTime.AddHours(-1), Now.UtcDateTime.AddDays(6));

        await CreateSut().HandleAsync(Command(new ConfirmEmailRequest(Address, Token) { NewPassword = NewPassword }));

        Result<AuthenticationResponse> rotated = await RotatePriorRefreshTokenAsync();
        rotated.IsFailure.Should().BeTrue("a refresh token issued before the claim must not keep the registrant signed in");
        rotated.Errors.Should().ContainSingle().Which.Type.Should().Be(ErrorType.Unauthorized);
        _sessions.Sessions.Where(s => s.UserId == AccountId).Should().OnlyContain(s => s.IsRevoked);
        otherAccountsSession.IsRevoked.Should().BeFalse("only the claimed account's sessions are revoked");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewPassword_RemovesTheSecondFactor(bool enrolled)
    {
        if (!enrolled)
        {
            _twoFactor.SeedPending("pending-secret");
        }

        await CreateSut().HandleAsync(Command(new ConfirmEmailRequest(Address, Token) { NewPassword = NewPassword }));

        _twoFactor.State!.IsTwoFactorEnabled.Should().BeFalse("a factor the registrant enrolled must not survive the claim");
        _twoFactor.State.TwoFactorSecret.Should().BeNull();
        _twoFactor.State.TwoFactorRecoveryCodeHashes.Should().BeEmpty();
    }

    // -- (a) signed in as the account --
    [Fact]
    public async Task SignedInAsTheAccount_TokenOnly_Confirms()
    {
        _currentUser.SetupGet(x => x.UserId).Returns(AccountId);
        var hashBefore = _user.PasswordHash.ToArray();

        Result result = await CreateSut().HandleAsync(Command(new ConfirmEmailRequest(Address, Token)));

        result.IsSuccess.Should().BeTrue();
        _user.IsEmailConfirmed.Should().BeTrue();
        _user.PasswordHash.Should().Equal(hashBefore);
        _tokens.IsRedeemable(Address, Token).Should().BeFalse();
    }

    [Fact]
    public async Task SignedInAsADifferentAccount_TokenOnly_IsRefusedWithThePasswordRequiredCode()
    {
        _currentUser.SetupGet(x => x.UserId).Returns(OtherAccountId);

        Result result = await CreateSut().HandleAsync(Command(new ConfirmEmailRequest(Address, Token)));

        result.Errors.Should().ContainSingle().Which.Code.Should().Be(AuthErrorCodes.EmailConfirmationPasswordRequired);
        _user.IsEmailConfirmed.Should().BeFalse();
        _tokens.ConsumeCalls.Should().Be(0);
    }

    // -- account without a password credential: confirmed as before --
    [Fact]
    public async Task AccountWithoutAPassword_TokenOnly_Anonymous_Confirms()
    {
        _user.PasswordHash = [];
        _user.PasswordSalt = [];

        Result result = await CreateSut().HandleAsync(Command(new ConfirmEmailRequest(Address, Token)));

        result.IsSuccess.Should().BeTrue("an external-login or link-only account is confirmed by the token alone");
        _user.IsEmailConfirmed.Should().BeTrue();
        _user.VerifiedEvents.Should().Be(1);
        _tokens.IsRedeemable(Address, Token).Should().BeFalse();
        _unitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        (await RotatePriorRefreshTokenAsync()).IsSuccess.Should().BeTrue("a token-only confirmation signs nobody out");
    }

    // -- UserEmailVerified: exactly once, only on success --
    [Theory]
    [InlineData("current-password")]
    [InlineData("new-password")]
    [InlineData("signed-in")]
    [InlineData("no-password")]
    public async Task VerifiedEvent_IsRaisedExactlyOnceOnSuccess_AndNotAgainOnARepeat(string proof)
    {
        var sut = CreateSut();
        var request = ArrangeProof(proof);

        (await sut.HandleAsync(Command(request))).IsSuccess.Should().BeTrue();
        _user.VerifiedEvents.Should().Be(1, "one completed confirmation is one announcement");

        Result repeat = await sut.HandleAsync(Command(request));

        repeat.IsFailure.Should().BeTrue("the spent token does not redeem again");
        _user.VerifiedEvents.Should().Be(1, "a repeat of the same link must not announce again");
    }

    [Theory]
    [InlineData("token-only")]
    [InlineData("wrong-password")]
    [InlineData("other-account")]
    [InlineData("locked-out")]
    [InlineData("bad-token")]
    public async Task VerifiedEvent_IsNeverRaisedOnARefusal(string refusal)
    {
        var request = new ConfirmEmailRequest(Address, Token);
        switch (refusal)
        {
            case "wrong-password":
                request = request with { CurrentPassword = "guess" };
                break;
            case "other-account":
                _currentUser.SetupGet(x => x.UserId).Returns(OtherAccountId);
                break;
            case "locked-out":
                _lockout.Seed(Address, failures: 5);
                request = request with { CurrentPassword = OldPassword };
                break;
            case "bad-token":
                request = new ConfirmEmailRequest(Address, "not-the-token") { NewPassword = NewPassword };
                break;
            default:
                break;
        }

        Result result = await CreateSut().HandleAsync(Command(request));

        result.IsFailure.Should().BeTrue();
        _user.VerifiedEvents.Should().Be(0);
        _user.IsEmailConfirmed.Should().BeFalse();
        _hasher.VerifyPassword(OldPassword, _user.PasswordHash, _user.PasswordSalt).Should().BeTrue("a refusal never changes the password");
        _twoFactor.State!.IsTwoFactorEnabled.Should().BeTrue("a refusal never removes the second factor");
        (await RotatePriorRefreshTokenAsync()).IsSuccess.Should().BeTrue("a refusal never revokes a session");
    }

    // -- Helpers --
    private ConfirmEmailRequest ArrangeProof(string proof)
    {
        var request = new ConfirmEmailRequest(Address, Token);
        switch (proof)
        {
            case "current-password":
                return request with { CurrentPassword = OldPassword };
            case "new-password":
                return request with { NewPassword = NewPassword };
            case "signed-in":
                _currentUser.SetupGet(x => x.UserId).Returns(AccountId);
                return request;
            default:
                _user.PasswordHash = [];
                _user.PasswordSalt = [];
                return request;
        }
    }

    private static TestConfirmEmailCommand Command(ConfirmEmailRequest request) => new(request);

    private ProofConfirmEmailHandler CreateSut() => new(
        _unitOfWork.Object,
        _tokens,
        _currentUser.Object,
        new AccountClaimService(_hasher, _lockout, _sessions, _twoFactor, _clock));

    /// <summary>Presents the token issued before the confirmation at the real refresh rotation.</summary>
    private Task<Result<AuthenticationResponse>> RotatePriorRefreshTokenAsync()
    {
        var tokenService = new Mock<ITokenService>();
        tokenService.Setup(t => t.GenerateRefreshToken()).Returns(() => "rotated-" + Guid.NewGuid().ToString("N"));
        var issuer = new AuthSessionIssuer(
            tokenService.Object,
            _sessions,
            Options.Create(new RefreshSessionSettings()),
            _clock);
        return issuer.RotateAsync(AccountId, PriorRefreshToken, _ => "access", ipAddress: null, userAgent: null, CancellationToken.None);
    }

    /// <summary>Stand-in for the app's <c>UserEmailVerified</c> announcement.</summary>
    public sealed record TestEmailVerified(UserIdentifierType UserId) : BaseDomainEvent;

    /// <summary>
    /// A password-holding user aggregate whose confirm transition raises <see cref="TestEmailVerified"/>,
    /// the way the app aggregates announce <c>UserEmailVerified</c>.
    /// </summary>
    public sealed class ProofUser
        : AuditableAggregateRootEntity<UserIdentifierType>, IEmailConfirmableUser, IPasswordChangeableUser, IEmailIdentifiedUser
    {
        public Email Email { get; set; } = Email.Create(Address).Value!;

        public byte[] PasswordHash { get; set; } = [];

        public byte[] PasswordSalt { get; set; } = [];

        public bool IsEmailConfirmed { get; private set; }

        public int VerifiedEvents => DomainEvents.OfType<TestEmailVerified>().Count();

        public Result ConfirmEmail()
        {
            if (!IsEmailConfirmed)
            {
                IsEmailConfirmed = true;
                AddDomainEvent(new TestEmailVerified(Id));
            }

            return Result.Success();
        }

        public Result ChangePassword(byte[] newPasswordHash, byte[] newPasswordSalt)
        {
            PasswordHash = newPasswordHash;
            PasswordSalt = newPasswordSalt;
            return Result.Success();
        }
    }

    /// <summary>A user that holds a password and offers no way to change it.</summary>
    public sealed class FixedPasswordUser : AuditableAggregateRootEntity<UserIdentifierType>, IEmailConfirmableUser, IAuthUser
    {
        public byte[] PasswordHash { get; set; } = [];

        public byte[] PasswordSalt { get; set; } = [];

        public bool IsEmailConfirmed { get; private set; }

        public Result ConfirmEmail()
        {
            IsEmailConfirmed = true;
            return Result.Success();
        }
    }

    /// <summary>The confirm handler of an app with such a user.</summary>
    public sealed class FixedPasswordConfirmEmailHandler(
        IUnitOfWork unitOfWork,
        IEmailConfirmationTokenService tokenService,
        ICurrentUserService currentUser,
        IAccountClaimService accountClaims)
        : ConfirmEmailHandlerBase<FixedPasswordUser, TestConfirmEmailCommand>(
            unitOfWork, tokenService, NullLogger.Instance, currentUser, accountClaims);

    /// <summary>The app's confirm handler over the shared base.</summary>
    public sealed class ProofConfirmEmailHandler(
        IUnitOfWork unitOfWork,
        IEmailConfirmationTokenService tokenService,
        ICurrentUserService currentUser,
        IAccountClaimService accountClaims)
        : ConfirmEmailHandlerBase<ProofUser, TestConfirmEmailCommand>(
            unitOfWork, tokenService, NullLogger.Instance, currentUser, accountClaims);

    /// <summary>A working hasher: salted SHA-256, so a wrong password genuinely fails verification.</summary>
    private sealed class Sha256PasswordHasher : IPasswordHasher
    {
        public (byte[] Hash, byte[] Salt) HashPassword(string password)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            return (Derive(password, salt), salt);
        }

        public bool VerifyPassword(string password, byte[] hash, byte[] salt) =>
            hash.Length > 0 && CryptographicOperations.FixedTimeEquals(Derive(password, salt), hash);

        private static byte[] Derive(string password, byte[] salt) =>
            SHA256.HashData([.. salt, .. Encoding.UTF8.GetBytes(password)]);
    }

    /// <summary>A per-address failed-attempt counter with the sign-in lockout threshold.</summary>
    private sealed class CountingLoginProtection(int maxFailedAttempts) : ILoginProtectionService
    {
        private readonly Dictionary<string, int> _failures = new(StringComparer.OrdinalIgnoreCase);

        public int FailedAttempts(string email) => _failures.GetValueOrDefault(email.Trim());

        public void Seed(string email, int failures) => _failures[email.Trim()] = failures;

        public Task<Result> CheckLockoutAsync(string email, CancellationToken cancellationToken = default) =>
            Task.FromResult(FailedAttempts(email) >= maxFailedAttempts
                ? Result.Failure(Error.TooManyRequests("Auth.TooManyAttempts", "Too many failed attempts."))
                : Result.Success());

        public Task IncrementFailedAttemptsAsync(string email, CancellationToken cancellationToken = default)
        {
            _failures[email.Trim()] = FailedAttempts(email) + 1;
            return Task.CompletedTask;
        }

        public Task ResetFailedAttemptsAsync(string email, CancellationToken cancellationToken = default)
        {
            _failures.Remove(email.Trim());
            return Task.CompletedTask;
        }

        public Task<Result> CheckRegistrationRateLimitAsync(string? ipAddress, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task IncrementRegistrationCountAsync(string? ipAddress, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    /// <summary>One outstanding single-use token per address: a check reads it, a consume removes it.</summary>
    private sealed class SingleUseTokenStore : IEmailConfirmationTokenService
    {
        private readonly Dictionary<string, (string Token, UserIdentifierType UserId)> _outstanding = new(StringComparer.OrdinalIgnoreCase);

        public int ConsumeCalls { get; private set; }

        public void Issue(string email, string token, UserIdentifierType userId) => _outstanding[email] = (token, userId);

        public bool IsRedeemable(string email, string token) =>
            _outstanding.TryGetValue(email, out var entry) && string.Equals(entry.Token, token, StringComparison.Ordinal);

        public Task<Result<string>> IssueAsync(string email, UserIdentifierType userId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Issuing is not under test.");

        public Task<Result<UserIdentifierType>> ValidateAsync(string email, string token, CancellationToken cancellationToken = default) =>
            Task.FromResult(IsRedeemable(email, token)
                ? Result.Success(_outstanding[email].UserId)
                : Result.Failure<UserIdentifierType>(EmailConfirmationErrors.InvalidToken()));

        public Task<Result<UserIdentifierType>> ValidateAndConsumeAsync(string email, string token, CancellationToken cancellationToken = default)
        {
            ConsumeCalls++;
            if (!IsRedeemable(email, token))
            {
                return Task.FromResult(Result.Failure<UserIdentifierType>(EmailConfirmationErrors.InvalidToken()));
            }

            var userId = _outstanding[email].UserId;
            _outstanding.Remove(email);
            return Task.FromResult(Result.Success(userId));
        }
    }
}
