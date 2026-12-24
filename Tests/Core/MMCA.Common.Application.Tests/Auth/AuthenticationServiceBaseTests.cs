using System.Globalization;
using System.Security.Claims;
using AwesomeAssertions;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Tests.Users.Lookup;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.ValueObjects.Contact;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Auth;

/// <summary>
/// Exercises the shared authentication workflow through a concrete test subclass:
/// validate-first ordering, the ADR-029 lockout/rate-limit gates, the untracked-then-tracked
/// dual fetch, and the multi-device refresh-session model (BR-205 rotation, BR-206 reuse detection,
/// hash-at-rest storage and the per-user session cap).
/// </summary>
public sealed class AuthenticationServiceBaseTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] HashedPassword = [9, 9, 9];
    private static readonly byte[] GeneratedSalt = [8, 8, 8];

    // ── LoginAsync ──
    [Fact]
    public async Task LoginAsync_WhenRequestInvalid_ReturnsValidationFailureWithoutLockoutCheck()
    {
        var (sut, mocks) = CreateSut(loginRequestValid: false);

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("bad", string.Empty));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().OnlyContain(e => e.Type == ErrorType.Validation);
        mocks.LoginProtection.Verify(
            x => x.CheckLockoutAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task LoginAsync_WhenLockedOut_ReturnsLockoutFailureWithoutTouchingCredentials()
    {
        var (sut, mocks) = CreateSut();
        var lockoutError = Error.TooManyRequests("Auth.TooManyAttempts", "Too many failed login attempts.");
        mocks.LoginProtection
            .Setup(x => x.CheckLockoutAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(lockoutError));
        sut.UntrackedUser = CreateTestUser(id: 1);

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "pw"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.TooManyAttempts" && e.Type == ErrorType.TooManyRequests);
        mocks.PasswordHasher.Verify(
            x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()),
            Times.Never);
    }

    [Fact]
    public async Task LoginAsync_WhenEmailUnknown_ReturnsInvalidCredentialsAndIncrementsFailedAttempts()
    {
        var (sut, mocks) = CreateSut();
        sut.UntrackedUser = null;

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("unknown@example.com", "pw"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.InvalidCredentials" && e.Type == ErrorType.Unauthorized);
        mocks.LoginProtection.Verify(
            x => x.IncrementFailedAttemptsAsync("unknown@example.com", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LoginAsync_WhenCandidateGateFails_ReturnsGateFailureOnlyAfterThePasswordIsVerified()
    {
        var (sut, mocks) = CreateSut();
        sut.UntrackedUser = CreateTestUser(id: 1);
        sut.LoginCandidateResult = Result.Failure(
            Error.Unauthorized("Auth.AccountDeactivated", "Account is deactivated."));

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "pw"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.AccountDeactivated");
        mocks.PasswordHasher.Verify(
            x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()),
            Times.Once,
            "the gate's distinct status is told only to a caller who proved the password, so account state is not readable without a credential");
        mocks.LoginProtection.Verify(
            x => x.IncrementFailedAttemptsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a gate rejection after a correct password is not a failed credential attempt");
    }

    [Fact]
    public async Task LoginAsync_WhenCandidateGateFailsAndThePasswordIsWrong_ReturnsInvalidCredentials()
    {
        var (sut, mocks) = CreateSut();
        sut.UntrackedUser = CreateTestUser(id: 1);
        sut.LoginCandidateResult = Result.Failure(
            Error.Unauthorized("Auth.AccountDeactivated", "Account is deactivated."));
        mocks.PasswordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns(false);

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "wrong"));

        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidCredentials",
            "an attacker with no credential must not be able to tell a deactivated account from a live one");
        mocks.LoginProtection.Verify(
            x => x.IncrementFailedAttemptsAsync("user@example.com", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "a wrong password against a gated account is still a failed attempt and must count toward lockout");
    }

    [Fact]
    public async Task LoginAsync_WhenTheAccountHasNoStoredCredential_ReturnsInvalidCredentialsWithoutVerifyingAgainstIt()
    {
        var (sut, mocks) = CreateSut();
        sut.UntrackedUser = CreateTestUser(id: 1, passwordHash: [], passwordSalt: []);
        mocks.PasswordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns(true);

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "anything"));

        result.IsFailure.Should().BeTrue(
            "an external-OAuth account carries empty credential material and must never authenticate by password");
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidCredentials");
        mocks.PasswordHasher.Verify(
            x => x.VerifyPassword(It.IsAny<string>(), It.Is<byte[]>(h => h.Length == 0), It.IsAny<byte[]>()),
            Times.Never,
            "the stored empty material is never handed to the hasher at all");
    }

    [Fact]
    public async Task LoginAsync_WhenTheEmailIsUnknown_StillPaysThePasswordVerificationCost()
    {
        var (sut, mocks) = CreateSut();
        sut.UntrackedUser = null;

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("unknown@example.com", "pw"));

        result.IsFailure.Should().BeTrue();
        mocks.PasswordHasher.Verify(
            x => x.BurnVerificationCost("pw"),
            Times.Once,
            "an unknown address must answer on the same timescale as a known one, or the response time is a membership oracle");
    }

    [Fact]
    public async Task LoginAsync_WhenTheEmailIsUnknown_PaysTheCostWithoutAssumingTheHashersMaterialSizes()
    {
        // A hasher that derives only for material of its own sizes (the shipped one rejects anything
        // else before deriving). Burning against fixed decoy material would cost nothing here.
        var (sut, mocks) = CreateSut();
        sut.UntrackedUser = null;

        // The interface's default burn runs (a hasher that does not override it), so the derivation
        // it costs is the hasher's own HashPassword.
        mocks.PasswordHasher.CallBase = true;
        var derivations = 0;
        mocks.PasswordHasher
            .Setup(x => x.HashPassword(It.IsAny<string>()))
            .Returns(() =>
            {
                derivations++;
                return (new byte[16], new byte[16]);
            });
        mocks.PasswordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns((string _, byte[] hash, byte[] salt) =>
            {
                if (hash.Length == 16 && salt.Length == 16)
                {
                    derivations++;
                }

                return false;
            });

        await sut.LoginAsync(new LoginRequest("unknown@example.com", "pw"));

        derivations.Should().Be(1, "the burn must cost one key derivation whatever material sizes the registered hasher uses");
    }

    [Fact]
    public async Task LoginAsync_WhenPasswordWrong_ReturnsInvalidCredentialsAndIncrementsFailedAttempts()
    {
        var (sut, mocks) = CreateSut();
        sut.UntrackedUser = CreateTestUser(id: 1);
        mocks.PasswordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns(false);

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "wrong"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidCredentials");
        mocks.LoginProtection.Verify(
            x => x.IncrementFailedAttemptsAsync("user@example.com", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LoginAsync_WhenTrackedRefetchMissing_ReturnsNotFound()
    {
        var (sut, mocks) = CreateSut();
        sut.UntrackedUser = CreateTestUser(id: 1);
        mocks.Repository
            .Setup(x => x.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TestAuthUser?)null);

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "pw"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Type == ErrorType.NotFound);
    }

    [Fact]
    public async Task LoginAsync_WhenCredentialsValid_OpensASessionAndResetsFailedAttempts()
    {
        var (sut, mocks) = CreateSut();
        ArrangeLoginFetch(sut, mocks, CreateTestUser(id: 1));

        Result<AuthenticationResponse> result = await sut.LoginAsync(
            new LoginRequest("user@example.com", "pw"), ipAddress: "10.0.0.7", userAgent: "unit-test-agent");

        result.IsSuccess.Should().BeTrue();
        result.Value.AccessToken.Should().Be("access-1");
        result.Value.RefreshToken.Should().Be("refresh-1");
        result.Value.AccessTokenExpiry.Should().Be(FixedNow.UtcDateTime.AddMinutes(15), "BR-205 access-token lifetime");

        var session = mocks.Sessions.Sessions.Should().ContainSingle().Subject;
        session.UserId.Should().Be(1);
        session.ExpiresAt.Should().Be(FixedNow.UtcDateTime.AddDays(7), "BR-205 refresh-token lifetime");
        session.CreatedAt.Should().Be(FixedNow.UtcDateTime);
        session.IsRevoked.Should().BeFalse();
        session.IpAddress.Should().Be("10.0.0.7");
        session.UserAgent.Should().Be("unit-test-agent");

        mocks.LoginProtection.Verify(
            x => x.ResetFailedAttemptsAsync("user@example.com", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        mocks.Sessions.SaveCount.Should().Be(1);
    }

    [Fact]
    public async Task LoginAsync_StoresOnlyTheHashOfTheRefreshToken()
    {
        var (sut, mocks) = CreateSut();
        ArrangeLoginFetch(sut, mocks, CreateTestUser(id: 1));

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "pw"));

        var session = mocks.Sessions.Sessions.Should().ContainSingle().Subject;
        session.TokenHash.Should().NotBe(result.Value.RefreshToken, "a stored plaintext token is a usable credential at rest");
        session.TokenHash.Should().Be(RefreshSession.HashToken(result.Value.RefreshToken));
        session.TokenHash.Should().HaveLength(RefreshSession.TokenHashLength);
    }

    [Fact]
    public async Task LoginAsync_LeavesTheUsersOtherDeviceSessionsAlone()
    {
        var (sut, mocks) = CreateSut();
        ArrangeLoginFetch(sut, mocks, CreateTestUser(id: 1));
        var phone = SeedSession(mocks, userId: 1, token: "phone-token");
        var laptop = SeedSession(mocks, userId: 1, token: "laptop-token");

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "pw"));

        result.IsSuccess.Should().BeTrue();
        phone.IsRevoked.Should().BeFalse("signing in on a new device must not sign the phone out");
        laptop.IsRevoked.Should().BeFalse();
        mocks.Sessions.Sessions.Should().HaveCount(3);
    }

    [Fact]
    public async Task LoginAsync_WhenTheSessionCapIsFull_RevokesTheOldestSession()
    {
        var (sut, mocks) = CreateSut(maxActiveSessionsPerUser: 3);
        ArrangeLoginFetch(sut, mocks, CreateTestUser(id: 1));
        var oldest = SeedSession(mocks, userId: 1, token: "oldest", createdAt: FixedNow.UtcDateTime.AddDays(-3));
        var middle = SeedSession(mocks, userId: 1, token: "middle", createdAt: FixedNow.UtcDateTime.AddDays(-2));
        var newest = SeedSession(mocks, userId: 1, token: "newest", createdAt: FixedNow.UtcDateTime.AddDays(-1));

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "pw"));

        result.IsSuccess.Should().BeTrue("the cap evicts rather than refusing a legitimate sign-in");
        oldest.IsRevoked.Should().BeTrue();
        oldest.ReasonRevoked.Should().Be(RefreshSession.ReasonSessionCap);
        middle.IsRevoked.Should().BeFalse();
        newest.IsRevoked.Should().BeFalse();
        mocks.Sessions.Sessions.Count(s => !s.IsRevoked).Should().Be(3, "the cap holds after the new session opens");
    }

    [Fact]
    public async Task LoginAsync_WhenTokenServiceReportsConfiguredLifetimes_UsesThemForExpiries()
    {
        var (sut, mocks) = CreateSut();
        mocks.TokenService.Setup(x => x.AccessTokenLifetime).Returns(TimeSpan.FromMinutes(30));
        mocks.TokenService.Setup(x => x.RefreshTokenLifetime).Returns(TimeSpan.FromDays(14));
        ArrangeLoginFetch(sut, mocks, CreateTestUser(id: 1));

        Result<AuthenticationResponse> result = await sut.LoginAsync(new LoginRequest("user@example.com", "pw"));

        result.IsSuccess.Should().BeTrue();
        result.Value.AccessTokenExpiry.Should().Be(
            FixedNow.UtcDateTime.AddMinutes(30),
            "Jwt:AccessTokenExpirationMinutes drives the reported expiry");
        mocks.Sessions.Sessions.Should().ContainSingle()
            .Which.ExpiresAt.Should().Be(
                FixedNow.UtcDateTime.AddDays(14),
                "Jwt:RefreshTokenExpirationDays drives the stored session expiry");
    }

    [Fact]
    public async Task LoginAsync_NormalizesEmailToValueObjectBeforeLookup()
    {
        var (sut, mocks) = CreateSut();
        sut.UntrackedUser = null;

        await sut.LoginAsync(new LoginRequest("Mixed.Case@Example.COM", "pw"));

        sut.Lookup.LookupCount.Should().Be(1);
        sut.Lookup.LastPredicateMatches(new TestAuthUser { Id = 1, Email = Email.Create("mixed.case@example.com").Value! })
            .Should().BeTrue("the lookup compares the normalized value object");
        sut.Lookup.LastPredicateMatches(new TestAuthUser { Id = 2, Email = Email.Create("other@example.com").Value! })
            .Should().BeFalse();
        mocks.LoginProtection.Verify(
            x => x.IncrementFailedAttemptsAsync("Mixed.Case@Example.COM", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "the failed-attempt key uses the raw request email");
    }

    // ── RegisterAsync ──
    [Fact]
    public async Task RegisterAsync_WhenRequestInvalid_ReturnsValidationFailure()
    {
        var (sut, mocks) = CreateSut(registerRequestValid: false);

        Result<AuthenticationResponse> result = await sut.RegisterAsync(
            new RegisterRequest("bad", string.Empty, "A", "B"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().OnlyContain(e => e.Type == ErrorType.Validation);
        mocks.LoginProtection.Verify(
            x => x.CheckRegistrationRateLimitAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RegisterAsync_WhenRateLimited_ReturnsRateLimitFailure()
    {
        var (sut, mocks) = CreateSut();
        mocks.LoginProtection
            .Setup(x => x.CheckRegistrationRateLimitAsync("10.0.0.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(
                Error.TooManyRequests("Auth.RegistrationRateLimitExceeded", "Too many registrations.")));

        Result<AuthenticationResponse> result = await sut.RegisterAsync(
            new RegisterRequest("new@example.com", "pw", "A", "B"), ipAddress: "10.0.0.1");

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.RegistrationRateLimitExceeded");
        mocks.Repository.Verify(
            x => x.AddAsync(It.IsAny<TestAuthUser>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RegisterAsync_WhenEmailAlreadyExists_ReturnsConflict()
    {
        var (sut, mocks) = CreateSut();
        sut.EmailExists = true;

        Result<AuthenticationResponse> result = await sut.RegisterAsync(
            new RegisterRequest("taken@example.com", "pw", "A", "B"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.EmailAlreadyExists" && e.Type == ErrorType.Conflict);
        mocks.Repository.Verify(
            x => x.AddAsync(It.IsAny<TestAuthUser>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // The email check and the insert are a check-then-act: two concurrent registrations for the
    // same address both pass the check and the loser fails on the unique Email index. That used to
    // escape as a 500; it now resolves to the same conflict a serialized pair would have produced.
    [Fact]
    public async Task RegisterAsync_WhenAConcurrentRegistrationWinsTheUniqueIndex_ReturnsConflict()
    {
        var (sut, mocks) = CreateSut();
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => sut.EmailExists = true)
            .ThrowsAsync(new InvalidOperationException("Cannot insert duplicate key row in index 'IX_Users_Email'."));

        Result<AuthenticationResponse> result = await sut.RegisterAsync(
            new RegisterRequest("racer@example.com", "pw", "A", "B"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.EmailAlreadyExists" && e.Type == ErrorType.Conflict);
        sut.EmailExistsCallCount.Should().Be(
            2,
            "the failed save is classified by re-checking the address, since this layer cannot name the EF exception type");
    }

    [Fact]
    public async Task RegisterAsync_WhenTheSaveFailsForAnyOtherReason_Rethrows()
    {
        var (sut, mocks) = CreateSut();
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection reset"));

        Func<Task> act = async () => await sut.RegisterAsync(
            new RegisterRequest("new@example.com", "pw", "A", "B"));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("connection reset", "the broad catch classifies, it does not swallow");
        sut.EmailExistsCallCount.Should().Be(2);
    }

    [Fact]
    public async Task RegisterAsync_WhenUserFactoryFails_ReturnsFactoryFailure()
    {
        var (sut, mocks) = CreateSut();
        sut.CreateUserResult = Result.Failure<TestAuthUser>(
            Error.Validation("User.InvalidName", "Name is invalid."));

        Result<AuthenticationResponse> result = await sut.RegisterAsync(
            new RegisterRequest("new@example.com", "pw", "A", "B"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "User.InvalidName");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RegisterAsync_WhenValid_PersistsUserOpensASessionAndCountsIp()
    {
        var (sut, mocks) = CreateSut();
        TestAuthUser? persisted = null;
        mocks.Repository
            .Setup(x => x.AddAsync(It.IsAny<TestAuthUser>(), It.IsAny<CancellationToken>()))
            .Callback<TestAuthUser, CancellationToken>((user, _) => persisted = user)
            .Returns(Task.CompletedTask);

        Result<AuthenticationResponse> result = await sut.RegisterAsync(
            new RegisterRequest("new@example.com", "pw", "A", "B"), ipAddress: "10.0.0.1");

        result.IsSuccess.Should().BeTrue();
        result.Value.AccessToken.Should().Be("access-77", "the token is minted from the registered user");
        result.Value.RefreshToken.Should().Be("refresh-1");
        result.Value.AccessTokenExpiry.Should().Be(FixedNow.UtcDateTime.AddMinutes(15));

        persisted.Should().NotBeNull();
        persisted!.PasswordHash.Should().Equal(HashedPassword, "the factory receives the hasher output");
        persisted.PasswordSalt.Should().Equal(GeneratedSalt);

        var session = mocks.Sessions.Sessions.Should().ContainSingle().Subject;
        session.UserId.Should().Be(77, "the session is opened after the insert assigns the id");
        session.TokenHash.Should().Be(RefreshSession.HashToken("refresh-1"));
        session.IpAddress.Should().Be("10.0.0.1");

        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        mocks.LoginProtection.Verify(
            x => x.IncrementRegistrationCountAsync("10.0.0.1", It.IsAny<CancellationToken>()),
            Times.Once,
            "BR-213 counts the registration against the caller's IP");
    }

    [Theory]
    [InlineData("es-MX", "es")]
    [InlineData("es", "es")]
    [InlineData("en-US", null)]
    [InlineData("qps-Ploc", null)]
    [InlineData("", null)]
    public async Task RegisterAsync_StoresTheRequestLanguageOnANewAccount_UnlessItIsTheDefaultOrThePseudoLocale(
        string requestCulture, string? expectedStored)
    {
        var (sut, mocks) = CreateSut();
        TestAuthUser? persisted = null;
        mocks.Repository
            .Setup(x => x.AddAsync(It.IsAny<TestAuthUser>(), It.IsAny<CancellationToken>()))
            .Callback<TestAuthUser, CancellationToken>((user, _) => persisted = user)
            .Returns(Task.CompletedTask);

        Result<AuthenticationResponse> result = await RegisterInCultureAsync(sut, requestCulture);

        result.IsSuccess.Should().BeTrue();
        persisted!.PreferredCulture.Should().Be(
            expectedStored,
            "the confirmation email is composed later, outside the request, in the stored culture");
    }

    [Fact]
    public async Task RegisterAsync_KeepsALanguageCreateUserAlreadySet()
    {
        var (sut, _) = CreateSut();
        var user = new TestAuthUser { Id = 77, PreferredCulture = "es", PreferredTheme = "dark" };
        sut.CreateUserResult = Result.Success(user);

        Result<AuthenticationResponse> result = await RegisterInCultureAsync(sut, "es-MX");

        result.IsSuccess.Should().BeTrue();
        user.UpdatePreferencesCalls.Should().Be(0, "an app's own CreateUser choice wins");
        user.PreferredTheme.Should().Be("dark");
    }

    [Fact]
    public async Task RegisterAsync_WhenStoringTheLanguageFails_ReturnsTheFailureAndSavesNothing()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestAuthUser
        {
            Id = 77,
            UpdatePreferencesResult = Result.Failure(Error.Validation("User.InvalidCulture", "Unsupported culture.")),
        };
        sut.CreateUserResult = Result.Success(user);

        Result<AuthenticationResponse> result = await RegisterInCultureAsync(sut, "es-MX");

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "User.InvalidCulture");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<Result<AuthenticationResponse>> RegisterInCultureAsync(TestAuthenticationService sut, string culture)
    {
        var original = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = string.IsNullOrEmpty(culture) ? CultureInfo.InvariantCulture : new CultureInfo(culture);
        try
        {
            return await sut.RegisterAsync(new RegisterRequest("new@example.com", "pw", "A", "B"), ipAddress: "10.0.0.1");
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    // ── RefreshTokenAsync ──
    [Fact]
    public async Task RefreshTokenAsync_WhenRequestInvalid_ReturnsValidationFailure()
    {
        var (sut, _) = CreateSut(refreshRequestValid: false);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest(string.Empty, string.Empty));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().OnlyContain(e => e.Type == ErrorType.Validation);
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenPrincipalInvalid_ReturnsInvalidToken()
    {
        var (sut, mocks) = CreateSut();
        mocks.TokenService
            .Setup(x => x.GetPrincipalFromExpiredToken("tampered"))
            .Returns((ClaimsPrincipal?)null);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("tampered", "refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.InvalidToken" && e.Type == ErrorType.Unauthorized);
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenSubjectClaimMissing_ReturnsInvalidTokenClaims()
    {
        var (sut, mocks) = CreateSut();
        mocks.TokenService
            .Setup(x => x.GetPrincipalFromExpiredToken(It.IsAny<string>()))
            .Returns(CreatePrincipal());

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.InvalidToken" && e.Message == "Invalid access token claims.");
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenSubjectClaimIsNotAnIdentifier_ReturnsInvalidTokenClaims()
    {
        var (sut, mocks) = CreateSut();
        mocks.TokenService
            .Setup(x => x.GetPrincipalFromExpiredToken(It.IsAny<string>()))
            .Returns(CreatePrincipal(new Claim(AuthClaimTypes.Subject, "not-an-id")));

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Message == "Invalid access token claims.");
    }

    // The bearer handler maps `sub` onto NameIdentifier by default, so the same token reaches the
    // workflow under either name depending on which pipeline produced the principal.
    [Fact]
    public async Task RefreshTokenAsync_AcceptsTheMappedNameIdentifierFormOfTheSubjectClaim()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var session = SeedSession(mocks, userId: 1, token: "stored-refresh");
        mocks.TokenService
            .Setup(x => x.GetPrincipalFromExpiredToken(It.IsAny<string>()))
            .Returns(CreatePrincipal(new Claim(ClaimTypes.NameIdentifier, "1")));
        mocks.Repository.Setup(x => x.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(user);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsSuccess.Should().BeTrue();
        session.IsRevoked.Should().BeTrue();
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenUserMissing_ReturnsUnauthorizedByDefault()
    {
        var (sut, mocks) = CreateSut();
        mocks.TokenService
            .Setup(x => x.GetPrincipalFromExpiredToken(It.IsAny<string>()))
            .Returns(CreatePrincipal(new Claim(AuthClaimTypes.Subject, "404")));
        mocks.Repository
            .Setup(x => x.GetByIdAsync(404, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TestAuthUser?)null);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.InvalidToken" && e.Type == ErrorType.Unauthorized,
            "a token for a vanished user is indistinguishable from an invalid token");
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenRefreshGateFails_ReturnsGateFailure()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var session = SeedSession(mocks, userId: 1, token: "stored-refresh");
        ArrangeRefreshFetch(mocks, user);
        sut.RefreshCandidateResult = Result.Failure(
            Error.Unauthorized("Auth.AccountDeactivated", "Account is deactivated."));

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.AccountDeactivated");
        session.IsRevoked.Should().BeFalse("a gate rejection is not a token problem");
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenTokenValid_RotatesTheSession()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var session = SeedSession(mocks, userId: 1, token: "stored-refresh");
        ArrangeRefreshFetch(mocks, user);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsSuccess.Should().BeTrue();
        result.Value.AccessToken.Should().Be("access-1");
        result.Value.RefreshToken.Should().Be("refresh-1");

        session.IsRevoked.Should().BeTrue("BR-205 rotates the presented session out of use");
        session.RevokedAt.Should().Be(FixedNow.UtcDateTime);
        session.ReasonRevoked.Should().Be(RefreshSession.ReasonRotated);
        session.ReplacedByTokenHash.Should().Be(
            RefreshSession.HashToken("refresh-1"),
            "the rotation chain must be walkable from the retired session to its successor");

        var successor = mocks.Sessions.Sessions.Should().ContainSingle(s => !s.IsRevoked).Subject;
        successor.TokenHash.Should().Be(RefreshSession.HashToken("refresh-1"));
        successor.ExpiresAt.Should().Be(FixedNow.UtcDateTime.AddDays(7));
    }

    [Fact]
    public async Task RefreshTokenAsync_RotationLeavesTheUsersOtherSessionsAlone()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        SeedSession(mocks, userId: 1, token: "stored-refresh");
        var otherDevice = SeedSession(mocks, userId: 1, token: "phone-token");
        ArrangeRefreshFetch(mocks, user);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsSuccess.Should().BeTrue();
        otherDevice.IsRevoked.Should().BeFalse();
    }

    // BR-206: a token that has already been rotated away comes back only if a copy outlived the
    // rotation, so the whole live family goes. The replay here arrives at the same instant as the
    // rotation, so the reuse grace is switched off to keep it a replay rather than a rotation race
    // (the grace itself is covered by AuthSessionIssuerReuseGraceTests).
    [Fact]
    public async Task RefreshTokenAsync_WhenARotatedTokenIsReplayed_RevokesTheWholeFamily()
    {
        var (sut, mocks) = CreateSut(reuseGraceSeconds: 0);
        var user = CreateTestUser(id: 1);
        SeedSession(mocks, userId: 1, token: "stored-refresh");
        var otherDevice = SeedSession(mocks, userId: 1, token: "phone-token");
        ArrangeRefreshFetch(mocks, user);

        // First use rotates it; the replay then arrives on the revoked row.
        await sut.RefreshTokenAsync(new RefreshTokenRequest("expired", "stored-refresh"));
        Result<AuthenticationResponse> replay = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        replay.IsFailure.Should().BeTrue();
        replay.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidRefreshToken");
        otherDevice.IsRevoked.Should().BeTrue("reuse detection cannot tell which device was stolen");
        otherDevice.ReasonRevoked.Should().Be(RefreshSession.ReasonReuseDetected);
        mocks.Sessions.Sessions.Should().OnlyContain(s => s.IsRevoked, "the successor minted by the first call goes too");
    }

    // A session revoked by a sign-out (one device, everywhere, password change or reset) or evicted by
    // the session cap has simply ended on that device. Its token coming back is not a theft signal:
    // only that request fails, and every other live session of the account keeps working.
    [Theory]
    [InlineData(RefreshSession.ReasonSignedOut)]
    [InlineData(RefreshSession.ReasonSessionCap)]
    public async Task RefreshTokenAsync_WhenTheSessionWasSignedOutOrEvicted_FailsWithoutRevokingOtherSessions(
        string reason)
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var presented = SeedSession(mocks, userId: 1, token: "stored-refresh");
        presented.Revoke(FixedNow.UtcDateTime.AddMinutes(-5), reason);
        var otherDevice = SeedSession(mocks, userId: 1, token: "phone-token");
        ArrangeRefreshFetch(mocks, user);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidRefreshToken");
        otherDevice.IsRevoked.Should().BeFalse("a signed-out or evicted session is not token reuse");
        presented.ReasonRevoked.Should().Be(reason, "the original revocation reason is kept");
        mocks.Sessions.Sessions.Count(s => !s.IsRevoked).Should().Be(1, "nothing new is minted for the stale token");
    }

    // A row already revoked as Rotated (with or without the successor link) is reuse when presented
    // again, so the whole live family goes (BR-206). A ReuseDetected row fails alone (L232, below).
    [Theory]
    [InlineData(RefreshSession.ReasonRotated)]
    public async Task RefreshTokenAsync_WhenTheSessionWasRotated_RevokesTheWholeFamily(
        string reason)
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var presented = SeedSession(mocks, userId: 1, token: "stored-refresh");
        presented.Revoke(FixedNow.UtcDateTime.AddMinutes(-5), reason);
        var otherDevice = SeedSession(mocks, userId: 1, token: "phone-token");
        ArrangeRefreshFetch(mocks, user);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidRefreshToken");
        otherDevice.IsRevoked.Should().BeTrue("a rotated token coming back is token reuse");
        otherDevice.ReasonRevoked.Should().Be(RefreshSession.ReasonReuseDetected);
    }

    // L232: a row already swept by an earlier reuse event is dead by construction; presenting it
    // fails that request alone, so the sessions the user re-established stay live.
    [Fact]
    public async Task RefreshTokenAsync_WhenTheSessionWasFlaggedAsReuse_FailsAlone_AndKeepsTheFamily()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var presented = SeedSession(mocks, userId: 1, token: "stored-refresh");
        presented.Revoke(FixedNow.UtcDateTime.AddMinutes(-5), RefreshSession.ReasonReuseDetected);
        var otherDevice = SeedSession(mocks, userId: 1, token: "phone-token");
        ArrangeRefreshFetch(mocks, user);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidRefreshToken");
        otherDevice.IsRevoked.Should().BeFalse("a token already swept by reuse detection is not a new theft signal");
        presented.ReasonRevoked.Should().Be(RefreshSession.ReasonReuseDetected, "the original revocation reason is kept");
    }

    // H35: two requests presenting the same still-live token both read an un-revoked row. The store
    // arbitrates; the request that loses the claim must not walk away with a second live successor.
    [Fact]
    public async Task RefreshTokenAsync_WhenTheRotationLosesTheRace_FailsAndRevokesTheFamily()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var presented = SeedSession(mocks, userId: 1, token: "stored-refresh");
        var otherDevice = SeedSession(mocks, userId: 1, token: "phone-token");
        var otherUsersSession = SeedSession(mocks, userId: 2, token: "someone-elses");
        ArrangeRefreshFetch(mocks, user);
        mocks.Sessions.RotationOutcome = () => false;

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidRefreshToken");
        mocks.Sessions.Sessions.Should().NotContain(
            s => string.Equals(s.TokenHash, RefreshSession.HashToken("refresh-1"), StringComparison.Ordinal),
            "the loser of the claim mints nothing");
        presented.IsRevoked.Should().BeTrue();
        otherDevice.IsRevoked.Should().BeTrue("losing the claim is indistinguishable from a replay (BR-206)");
        otherDevice.ReasonRevoked.Should().Be(RefreshSession.ReasonReuseDetected);
        otherUsersSession.IsRevoked.Should().BeFalse("family revocation is scoped to the token's own user");
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenTheRotationWinsTheClaim_StillRotates()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var presented = SeedSession(mocks, userId: 1, token: "stored-refresh");
        ArrangeRefreshFetch(mocks, user);
        mocks.Sessions.RotationOutcome = () => true;

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsSuccess.Should().BeTrue();
        result.Value.RefreshToken.Should().Be("refresh-1");
        presented.IsRevoked.Should().BeTrue();
        presented.ReplacedByTokenHash.Should().Be(RefreshSession.HashToken("refresh-1"));
        mocks.Sessions.Sessions.Should().ContainSingle(s => !s.IsRevoked);
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenSessionExpired_FailsWithoutRevokingTheFamily()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        SeedSession(
            mocks,
            userId: 1,
            token: "stored-refresh",
            createdAt: FixedNow.UtcDateTime.AddDays(-8),
            expiresAt: FixedNow.UtcDateTime.AddSeconds(-1));
        var otherDevice = SeedSession(mocks, userId: 1, token: "phone-token");
        ArrangeRefreshFetch(mocks, user);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "stored-refresh"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidRefreshToken");
        otherDevice.IsRevoked.Should().BeFalse(
            "an expired session is an ordinary end of life, not a theft signal");
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenTokenUnknown_FailsWithoutRevokingTheFamily()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var live = SeedSession(mocks, userId: 1, token: "stored-refresh");
        ArrangeRefreshFetch(mocks, user);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "never-issued"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidRefreshToken");
        live.IsRevoked.Should().BeFalse(
            "an unknown hash proves nothing, and revoking on it would be a sign-out-everywhere lever");
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenTheTokenBelongsToAnotherUser_Fails()
    {
        var (sut, mocks) = CreateSut();
        var user = CreateTestUser(id: 1);
        var otherUsersSession = SeedSession(mocks, userId: 2, token: "someone-elses");
        ArrangeRefreshFetch(mocks, user);

        Result<AuthenticationResponse> result = await sut.RefreshTokenAsync(
            new RefreshTokenRequest("expired", "someone-elses"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidRefreshToken");
        otherUsersSession.IsRevoked.Should().BeFalse();
    }

    // ── RevokeTokenAsync / RevokeAllSessionsAsync ──
    [Fact]
    public async Task RevokeTokenAsync_WhenUserMissing_ReturnsNotFound()
    {
        var (sut, mocks) = CreateSut();
        mocks.Repository
            .Setup(x => x.GetByIdAsync(404, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TestAuthUser?)null);

        Result result = await sut.RevokeTokenAsync(404);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Type == ErrorType.NotFound);
        mocks.Sessions.SaveCount.Should().Be(0);
    }

    [Fact]
    public async Task RevokeTokenAsync_WithTheDevicesToken_RevokesOnlyThatSession()
    {
        var (sut, mocks) = CreateSut();
        mocks.Repository.Setup(x => x.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(CreateTestUser(id: 5));
        var thisDevice = SeedSession(mocks, userId: 5, token: "this-device");
        var otherDevice = SeedSession(mocks, userId: 5, token: "other-device");

        Result result = await sut.RevokeTokenAsync(5, "this-device");

        result.IsSuccess.Should().BeTrue();
        thisDevice.IsRevoked.Should().BeTrue();
        thisDevice.ReasonRevoked.Should().Be(RefreshSession.ReasonSignedOut);
        otherDevice.IsRevoked.Should().BeFalse("signing one device out is not signing out everywhere");
    }

    [Fact]
    public async Task RevokeTokenAsync_WithoutAToken_RevokesEverySession()
    {
        var (sut, mocks) = CreateSut();
        mocks.Repository.Setup(x => x.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(CreateTestUser(id: 5));
        var first = SeedSession(mocks, userId: 5, token: "first");
        var second = SeedSession(mocks, userId: 5, token: "second");

        Result result = await sut.RevokeTokenAsync(5);

        result.IsSuccess.Should().BeTrue();
        first.IsRevoked.Should().BeTrue();
        second.IsRevoked.Should().BeTrue();
        mocks.Sessions.SaveCount.Should().Be(1);
    }

    [Fact]
    public async Task RevokeAllSessionsAsync_RevokesEveryLiveSessionOfThatUserOnly()
    {
        var (sut, mocks) = CreateSut();
        mocks.Repository.Setup(x => x.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(CreateTestUser(id: 5));
        var mine = SeedSession(mocks, userId: 5, token: "mine");
        var someoneElse = SeedSession(mocks, userId: 6, token: "theirs");

        Result result = await sut.RevokeAllSessionsAsync(5);

        result.IsSuccess.Should().BeTrue();
        mine.IsRevoked.Should().BeTrue();
        mine.ReasonRevoked.Should().Be(RefreshSession.ReasonSignedOut);
        someoneElse.IsRevoked.Should().BeFalse();
    }

    [Fact]
    public async Task RevokeAllSessionsAsync_WhenUserMissing_ReturnsNotFound()
    {
        var (sut, mocks) = CreateSut();
        mocks.Repository
            .Setup(x => x.GetByIdAsync(404, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TestAuthUser?)null);

        Result result = await sut.RevokeAllSessionsAsync(404);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Type == ErrorType.NotFound);
    }

    // ── Helpers ──
    private static TestAuthUser CreateTestUser(UserIdentifierType id) => new() { Id = id };

    private static TestAuthUser CreateTestUser(UserIdentifierType id, byte[] passwordHash, byte[] passwordSalt) =>
        new() { Id = id, PasswordHash = passwordHash, PasswordSalt = passwordSalt };

    private static ClaimsPrincipal CreatePrincipal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, authenticationType: "Test"));

    private static void ArrangeLoginFetch(TestAuthenticationService sut, ServiceMocks mocks, TestAuthUser user)
    {
        sut.UntrackedUser = user;
        mocks.Repository
            .Setup(x => x.GetByIdAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
    }

    private static void ArrangeRefreshFetch(ServiceMocks mocks, TestAuthUser user)
    {
        mocks.TokenService
            .Setup(x => x.GetPrincipalFromExpiredToken(It.IsAny<string>()))
            .Returns(CreatePrincipal(new Claim(AuthClaimTypes.Subject, user.Id.ToString(CultureInfo.InvariantCulture))));
        mocks.Repository
            .Setup(x => x.GetByIdAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
    }

    private static RefreshSession SeedSession(
        ServiceMocks mocks,
        UserIdentifierType userId,
        string token,
        DateTime? createdAt = null,
        DateTime? expiresAt = null)
    {
        var created = createdAt ?? FixedNow.UtcDateTime.AddHours(-1);
        var session = RefreshSession.Create(
            userId,
            token,
            created,
            expiresAt ?? created.AddDays(7)).Value!;
        mocks.Sessions.Seed(session);
        return session;
    }

    private static Mock<IValidator<TRequest>> CreateValidatorMock<TRequest>(bool isValid)
    {
        var validator = new Mock<IValidator<TRequest>>();
        ValidationResult validationResult = isValid
            ? new ValidationResult()
            : new ValidationResult([new ValidationFailure("Property", "Property is invalid.")]);
        validator
            .Setup(x => x.ValidateAsync(It.IsAny<TRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(validationResult);
        return validator;
    }

    private sealed record ServiceMocks(
        Mock<IUnitOfWork> UnitOfWork,
        Mock<IRepository<TestAuthUser, UserIdentifierType>> Repository,
        Mock<ITokenService> TokenService,
        Mock<IPasswordHasher> PasswordHasher,
        Mock<ILoginProtectionService> LoginProtection,
        InMemoryRefreshSessionStore Sessions);

    private static (TestAuthenticationService Sut, ServiceMocks Mocks) CreateSut(
        bool loginRequestValid = true,
        bool registerRequestValid = true,
        bool refreshRequestValid = true,
        int maxActiveSessionsPerUser = 10,
        int reuseGraceSeconds = 10)
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository<TestAuthUser, UserIdentifierType>>();
        var tokenService = new Mock<ITokenService>();
        var passwordHasher = new Mock<IPasswordHasher>();
        var loginProtection = new Mock<ILoginProtectionService>();
        var sessions = new InMemoryRefreshSessionStore();

        unitOfWork
            .Setup(x => x.GetRepository<TestAuthUser, UserIdentifierType>())
            .Returns(repository.Object);
        unitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        // Distinct per call: rotation mints a successor while the predecessor is still in play, so a
        // constant would make the two sessions collide on the unique token hash.
        var issued = 0;
        tokenService
            .Setup(x => x.GenerateRefreshToken())
            .Returns(() => string.Create(CultureInfo.InvariantCulture, $"refresh-{++issued}"));

        passwordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns(true);
        passwordHasher
            .Setup(x => x.HashPassword(It.IsAny<string>()))
            .Returns((HashedPassword, GeneratedSalt));

        loginProtection
            .Setup(x => x.CheckLockoutAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        loginProtection
            .Setup(x => x.CheckRegistrationRateLimitAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var validators = new AuthenticationValidators(
            CreateValidatorMock<LoginRequest>(loginRequestValid).Object,
            CreateValidatorMock<RegisterRequest>(registerRequestValid).Object,
            CreateValidatorMock<RefreshTokenRequest>(refreshRequestValid).Object, NullLoggerFactory.Instance);

        var sut = new TestAuthenticationService(
            unitOfWork.Object,
            tokenService.Object,
            passwordHasher.Object,
            loginProtection.Object,
            new FixedTimeProvider(FixedNow),
            validators,
            sessions,
            Options.Create(new RefreshSessionSettings
            {
                MaxActiveSessionsPerUser = maxActiveSessionsPerUser,
                ReuseGraceSeconds = reuseGraceSeconds,
            }));

        var mocks = new ServiceMocks(unitOfWork, repository, tokenService, passwordHasher, loginProtection, sessions);
        return (sut, mocks);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

/// <summary>
/// Minimal <c>User</c> aggregate standing in for an app's Identity user. Public (not nested)
/// because Moq must proxy <c>IRepository</c> closed over this type.
/// </summary>
public sealed class TestAuthUser : AuditableAggregateRootEntity<UserIdentifierType>, IAuthUser, IUserPreferences, IEmailIdentifiedUser
{
    public Email Email { get; set; } = Email.Create("user@example.com").Value!;

    public byte[] PasswordHash { get; set; } = [1, 2, 3];

    public byte[] PasswordSalt { get; set; } = [4, 5, 6];

    public string? PreferredCulture { get; set; }

    public string? PreferredTheme { get; set; }

    public int UpdatePreferencesCalls { get; private set; }

    /// <summary>The aggregate's invariant outcome for <see cref="UpdatePreferences"/>; success by default.</summary>
    public Result UpdatePreferencesResult { get; set; } = Result.Success();

    public Result UpdatePreferences(string? preferredCulture, string? preferredTheme)
    {
        UpdatePreferencesCalls++;
        if (UpdatePreferencesResult.IsFailure)
        {
            return UpdatePreferencesResult;
        }

        PreferredCulture = preferredCulture;
        PreferredTheme = preferredTheme;
        return Result.Success();
    }
}

/// <summary>Concrete subclass supplying the per-app hooks the shared workflow calls.</summary>
public sealed class TestAuthenticationService(
    IUnitOfWork unitOfWork,
    ITokenService tokenService,
    IPasswordHasher passwordHasher,
    ILoginProtectionService loginProtection,
    TimeProvider timeProvider,
    AuthenticationValidators validators,
    IRefreshSessionStore refreshSessions,
    IOptions<RefreshSessionSettings> refreshSessionSettings)
    : AuthenticationServiceBase<TestAuthUser>(
        unitOfWork,
        passwordHasher,
        loginProtection,
        validators,
        new AuthSessionIssuer(tokenService, refreshSessions, refreshSessionSettings, timeProvider))
{
    // The external sign-in is app-level and these tests never reach it.
    public override Task<Result<AuthenticationResponse>> ExternalLoginAsync(
        string loginProvider,
        string providerKey,
        string email,
        string firstName,
        string lastName,
        bool emailVerified,
        string? twoFactorCode,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>The framework\'s by-address read, as the workflow performed it.</summary>
    public UserLookupStub<TestAuthUser> Lookup { get; } = UserLookupStub.Wire<TestAuthUser>(unitOfWork);

    /// <summary>The account the framework's by-address read answers.</summary>
    public TestAuthUser? UntrackedUser
    {
        get => Lookup.Found;
        set => Lookup.Found = value;
    }

    public bool EmailExists { get; set; }

    /// <summary>Times the base asked. The post-save re-check that classifies a failed insert is the second.</summary>
    public int EmailExistsCallCount { get; private set; }

    public Result<TestAuthUser>? CreateUserResult { get; set; }

    public Result LoginCandidateResult { get; set; } = Result.Success();

    public Result RefreshCandidateResult { get; set; } = Result.Success();

    protected override Task<bool> EmailExistsAsync(Email? email, CancellationToken cancellationToken)
    {
        EmailExistsCallCount++;
        return Task.FromResult(EmailExists);
    }

    protected override Result<TestAuthUser> CreateUser(RegisterRequest request, byte[] passwordHash, byte[] passwordSalt) =>
        CreateUserResult ?? Result.Success(new TestAuthUser
        {
            Id = 77,
            PasswordHash = passwordHash,
            PasswordSalt = passwordSalt,
        });

    protected override Task<string> GetDisplayNameAsync(TestAuthUser user, CancellationToken cancellationToken) =>
        Task.FromResult("Test User");

    protected override string CreateAccessToken(TestAuthUser user, AccessTokenContext context) =>
        string.Create(CultureInfo.InvariantCulture, $"access-{user.Id}");

    protected override Task<Result> ValidateLoginCandidateAsync(TestAuthUser untrackedUser, CancellationToken cancellationToken) =>
        Task.FromResult(LoginCandidateResult);

    protected override Task<Result> ValidateRefreshCandidateAsync(TestAuthUser user, CancellationToken cancellationToken) =>
        Task.FromResult(RefreshCandidateResult);
}
