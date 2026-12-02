using System.Globalization;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.SignInLinks;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Tests.Auth.SignIn;
using MMCA.Common.Application.Tests.Users.Lookup;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.Users.UseCases.SignInLinks;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.ValueObjects.Contact;
using Moq;

namespace MMCA.Common.Application.Tests.Users;

/// <summary>
/// Exercises the two shared sign-in-link use-case bases: the send side queues itself inline (the same
/// answer for every address), does the work on the durable path
/// and never creates an account, and the redeem side spends the token first,
/// collapses every rejection to one error, confirms the address, creates an invited account only
/// through the app hook, and opens the session through the authentication service.
/// </summary>
public sealed class SignInLinkHandlerBaseTests
{
    private const string KnownEmail = "user@example.com";
    private const string SignInUrl = "https://app.example.com/auth/sign-in-link";
    private const string IssuedToken = "issued-sign-in-token";
    private const UserIdentifierType TestUserId = 31;

    private static readonly AuthenticationResponse Issued = new("access", "refresh", DateTime.UtcNow.AddMinutes(15));

    // ── Send ──
    [Fact]
    public async Task Send_WhenDisabled_SucceedsWithoutLookupOrEmail()
    {
        var (sut, mocks) = CreateSendSut(enabled: false);

        Result inline = await sut.HandleAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));
        Result durable = await sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        inline.IsSuccess.Should().BeTrue();
        durable.IsSuccess.Should().BeTrue();
        mocks.Scheduled.Should().BeEmpty("a disabled feature queues nothing");
        sut.LookupCount.Should().Be(0);
        VerifyNoEmail(mocks);
    }

    // N3: with the feature on, the inline dispatch (the anonymous endpoint) only queues the command.
    // It never looks the address up, so its answer and its work are the same for every address.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Send_Inline_SchedulesTheCommand_WithoutLookupIssueOrEmail(bool accountExists)
    {
        var (sut, mocks) = CreateSendSut();
        sut.Found = accountExists ? new ConfirmableUser { Id = TestUserId } : null;
        var command = new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail));

        Result result = await sut.HandleAsync(command);

        result.IsSuccess.Should().BeTrue();
        mocks.Scheduled.Should().ContainSingle().Which.Should().BeSameAs(command);
        sut.LookupCount.Should().Be(0);
        mocks.TokenService.Verify(
            x => x.IssueAsync(It.IsAny<string>(), It.IsAny<SignInLinkPurpose>(), It.IsAny<SignInLinkProfile?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task Send_Inline_WhenTheCommandCannotBeScheduled_ReturnsTheFailure()
    {
        // A queue write failure does not depend on the address, so returning it is no oracle.
        var (sut, mocks) = CreateSendSut();
        mocks.Scheduler
            .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<Guid>(Error.Unexpected("InternalCommand.Write", "row could not be written")));

        Result result = await sut.HandleAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "InternalCommand.Write");
    }

    [Fact]
    public async Task Send_OnTheDurablePath_WhenThrottled_CompletesWithoutEmailing()
    {
        // Every row comes from an anonymous request, so a refusal is the per-address limit doing its
        // job: retrying it would turn a request flood into a stream of mails.
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId };
        mocks.TokenService
            .Setup(x => x.IssueAsync(It.IsAny<string>(), It.IsAny<SignInLinkPurpose>(), It.IsAny<SignInLinkProfile?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<string>(Error.TooManyRequests("Authentication.SignInLinkThrottled", "Too many.")));

        Result result = await sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task Send_WhenTheAddressIsUnknown_SucceedsWithoutIssuingOrEmailing()
    {
        var (sut, mocks) = CreateSendSut();

        Result result = await sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue("an unknown address must be indistinguishable from a known one");
        mocks.TokenService.Verify(
            x => x.IssueAsync(It.IsAny<string>(), It.IsAny<SignInLinkPurpose>(), It.IsAny<SignInLinkProfile?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task Send_ForAKnownAccount_EmailsAFragmentLinkForTheSignInPurpose()
    {
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId };

        Result result = await sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        mocks.TokenService.Verify(
            x => x.IssueAsync(KnownEmail, SignInLinkPurpose.SignIn, null, It.IsAny<CancellationToken>()),
            Times.Once);
        mocks.SentTo.Should().Be(KnownEmail);
        mocks.SentBody.Should().Contain(SignInUrl + "#email=", "the token rides the fragment, never the query string");
        mocks.SentBody.Should().Contain("token=" + IssuedToken);
    }

    [Fact]
    public async Task Send_OnTheDurablePath_WhenTheEmailFails_PropagatesSoTheRowRetries()
    {
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId };
        mocks.EmailSender
            .Setup(x => x.SendAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("relay is down"));

        Func<Task> act = () => sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        await act.Should().ThrowAsync<InvalidOperationException>("the processor records the exception and retries the row");
    }

    // ── Send: the no-account extension point ──
    [Fact]
    public async Task Send_WhenTheAddressIsUnknown_AwaitsTheNoAccountExtensionPointWithTheNormalizedAddress()
    {
        var pending = new TaskCompletionSource();
        var (sut, mocks) = CreateNoAccountSut((_, _) => pending.Task);

        Task<Result> handling = sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest("  User@Example.com ")));

        handling.IsCompleted.Should().BeFalse("the handler answers only after the extension point's work completes");
        pending.SetResult();
        Result result = await handling;

        result.IsSuccess.Should().BeTrue();
        sut.NoAccountCalls.Should().ContainSingle().Which.Should().Be(Email.Create("  User@Example.com ").Value!.Value);
        mocks.TokenService.Verify(
            x => x.IssueAsync(It.IsAny<string>(), It.IsAny<SignInLinkPurpose>(), It.IsAny<SignInLinkProfile?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task Send_ForAKnownAccount_DoesNotCallTheNoAccountExtensionPoint()
    {
        var (sut, mocks) = CreateNoAccountSut((_, _) => Task.CompletedTask);
        sut.Found = new ConfirmableUser { Id = TestUserId };

        Result result = await sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        sut.NoAccountCalls.Should().BeEmpty();
        mocks.SentTo.Should().Be(KnownEmail);
    }

    [Theory]
    [InlineData(false, KnownEmail)]
    [InlineData(true, "not-an-address")]
    public async Task Send_WhenDisabledOrTheAddressIsMalformed_DoesNotCallTheNoAccountExtensionPoint(bool enabled, string address)
    {
        var (sut, _) = CreateNoAccountSut((_, _) => Task.CompletedTask, enabled);

        Result result = await sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(address)));

        result.IsSuccess.Should().BeTrue();
        sut.NoAccountCalls.Should().BeEmpty("the extension point runs only for a well-formed address that holds no account");
    }

    [Fact]
    public async Task Send_WhenTheNoAccountExtensionPointThrows_StillSucceeds_AndLogsAWarningWithoutTheAddress()
    {
        var (sut, mocks) = CreateNoAccountSut((_, _) => throw new InvalidOperationException("invitation store is down"));

        Result result = await sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue("the answer must not depend on what the override does");
        result.Errors.Should().BeEmpty();
        sut.NoAccountCalls.Should().ContainSingle();
        var warning = sut.Log.Lines.Should().ContainSingle(line => line.Level == LogLevel.Warning).Subject;
        warning.Message.Should().NotContainEquivalentOf(KnownEmail, "the failure line must not identify the address that had no account");
        sut.Log.Lines.Should().OnlyContain(line => !line.Message.Contains(KnownEmail, StringComparison.OrdinalIgnoreCase));
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task Send_WhenTheNoAccountExtensionPointFaultsAsynchronously_StillSucceeds()
    {
        var (sut, _) = CreateNoAccountSut((_, _) => Task.FromException(new InvalidOperationException("faulted")));

        Result result = await sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        sut.Log.Lines.Should().ContainSingle(line => line.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Send_WhenTheNoAccountExtensionPointIsCancelled_LetsTheCancellationThrough()
    {
        var (sut, _) = CreateNoAccountSut((_, _) => throw new OperationCanceledException());

        Func<Task> act = () => sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Send_TheDefaultNoAccountExtensionPoint_LeavesTheUnknownAddressAnswerUnchanged()
    {
        var (sut, mocks) = CreateSendSut();

        Result result = await sut.HandleDurablyAsync(new TestSendSignInLinkCommand(new SendSignInLinkRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        VerifyNoEmail(mocks);
    }

    // ── Redeem ──
    [Fact]
    public async Task Redeem_ForAnExistingAccount_ConfirmsTheAddressAndOpensASession()
    {
        var user = new ConfirmableUser { Id = TestUserId, Confirmed = false };
        var (sut, mocks) = CreateRedeemSut(user, new SignInLinkGrant(SignInLinkPurpose.SignIn, null));

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(Issued);
        user.Confirmed.Should().BeTrue("redeeming the link proves the caller reads the mailbox");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        mocks.Auth.Verify(x => x.SignInVerifiedEmailOwnerAsync(TestUserId, "10.0.0.1", "agent", It.IsAny<CancellationToken>()), Times.Once);
        sut.OwnershipProvedCount.Should().Be(1);
        sut.LastConfirmedByThisRedemption.Should().BeTrue("the aggregate's confirm transition ran in this redemption");
        sut.LookupCount.Should().Be(1);
        sut.Lookup.LastAsTracking.Should().BeFalse("the account is re-fetched tracked by id before it changes");
        sut.Lookup.LastIgnoreQueryFilters.Should().BeFalse("a deleted account is never found by its old address");
    }

    [Fact]
    public async Task Redeem_ForAnAlreadyConfirmedAccount_DoesNotSave()
    {
        var user = new ConfirmableUser { Id = TestUserId, Confirmed = true };
        var (sut, mocks) = CreateRedeemSut(user, new SignInLinkGrant(SignInLinkPurpose.SignIn, null));

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.IsSuccess.Should().BeTrue();
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        sut.OwnershipProvedCount.Should().Be(1);
        sut.LastConfirmedByThisRedemption.Should().BeFalse("the address was already confirmed, so this redemption confirmed nothing");
    }

    [Fact]
    public async Task Redeem_WithARejectedToken_FailsWithTheGenericErrorBeforeAnyLookup()
    {
        var (sut, mocks) = CreateRedeemSut(user: null, grant: null);

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.Errors.Should().ContainSingle(e => e.Code == SignInLinkErrors.InvalidLinkCode);
        sut.LookupCount.Should().Be(0, "looking the account up before spending the token would be an oracle");
        mocks.Auth.Verify(
            x => x.SignInVerifiedEmailOwnerAsync(It.IsAny<UserIdentifierType>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Redeem_WhenDisabled_FailsWithoutSpendingTheToken()
    {
        var (sut, mocks) = CreateRedeemSut(new ConfirmableUser { Id = TestUserId }, new SignInLinkGrant(SignInLinkPurpose.SignIn, null), enabled: false);

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.Errors.Should().ContainSingle(e => e.Code == SignInLinkErrors.InvalidLinkCode);
        mocks.TokenService.Verify(
            x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Redeem_ASignInLinkForAnAddressWithNoAccount_FailsWithoutProvisioning()
    {
        var (sut, _) = CreateRedeemSut(user: null, new SignInLinkGrant(SignInLinkPurpose.SignIn, null));

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.Errors.Should().ContainSingle(e => e.Code == SignInLinkErrors.InvalidLinkCode);
        sut.ProvisionCount.Should().Be(0, "only an invitation carrying a profile may create an account");
    }

    [Fact]
    public async Task Redeem_AnInviteWithTheDefaultHook_RefusesToCreateTheAccount()
    {
        var (sut, mocks) = CreateRedeemSut(
            user: null,
            new SignInLinkGrant(SignInLinkPurpose.Invite, new SignInLinkProfile("Ada", "Lovelace")),
            provisions: false);

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.Errors.Should().ContainSingle(e => e.Code == SignInLinkErrors.InvalidLinkCode);
        mocks.Repository.Verify(x => x.AddAsync(It.IsAny<ConfirmableUser>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Redeem_AnInviteForANewAddress_CreatesAConfirmedAccountAndOpensASession()
    {
        var (sut, mocks) = CreateRedeemSut(
            user: null,
            new SignInLinkGrant(SignInLinkPurpose.Invite, new SignInLinkProfile("Ada", "Lovelace")));

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand(acceptedTerms: true));

        result.IsSuccess.Should().BeTrue();
        sut.ProvisionCount.Should().Be(1);
        sut.LastProvisionRequest!.Value.AcceptedTerms.Should().BeTrue("the hook reads the consent the page collected");
        sut.Provisioned!.Confirmed.Should().BeTrue();
        mocks.Repository.Verify(x => x.AddAsync(sut.Provisioned, It.IsAny<CancellationToken>()), Times.Once);
        sut.ProvisionedHookCount.Should().Be(1);
        sut.OwnershipProvedCount.Should().Be(1);
        sut.LastConfirmedByThisRedemption.Should().BeTrue("the provisioned account was created unconfirmed and confirmed by this redemption");
    }

    [Fact]
    public async Task Redeem_AnInviteWhoseInsertLosesARace_ReturnsTheEmailConflict_AndSavesNothingMore()
    {
        var (sut, mocks) = CreateRedeemSut(
            user: null,
            new SignInLinkGrant(SignInLinkPurpose.Invite, new SignInLinkProfile("Ada", "Lovelace")));

        // The unique email index refuses this insert because a concurrent redemption (or a
        // registration) created the account between the lookup and the save.
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => sut.Found = new ConfirmableUser { Id = 7, Confirmed = true })
            .ThrowsAsync(new InvalidOperationException("unique index violation"));

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand(acceptedTerms: true));

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be(AuthErrorCodes.EmailAlreadyExists);
        error.Type.Should().Be(ErrorType.Conflict);
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        sut.ProvisionedHookCount.Should().Be(0, "the account this redemption tried to create was never saved");
        mocks.Auth.Verify(
            x => x.SignInVerifiedEmailOwnerAsync(It.IsAny<UserIdentifierType>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "continuing would re-issue the failed insert on the session save");
    }

    [Fact]
    public async Task Redeem_AnInviteWhoseSaveFailsForAnotherReason_Rethrows()
    {
        var (sut, mocks) = CreateRedeemSut(
            user: null,
            new SignInLinkGrant(SignInLinkPurpose.Invite, new SignInLinkProfile("Ada", "Lovelace")));
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        var act = () => sut.HandleAsync(RedeemCommand(acceptedTerms: true));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("database unavailable");
        sut.ProvisionedHookCount.Should().Be(0);
    }

    [Fact]
    public async Task Redeem_WhenTheSessionIsRefused_ReturnsTheRefusal()
    {
        var (sut, mocks) = CreateRedeemSut(new ConfirmableUser { Id = TestUserId, Confirmed = true }, new SignInLinkGrant(SignInLinkPurpose.SignIn, null));
        mocks.Auth
            .Setup(x => x.SignInVerifiedEmailOwnerAsync(TestUserId, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<AuthenticationResponse>(SignInLinkErrors.SecondFactorRequired()));

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.Errors.Should().ContainSingle(e => e.Code == SignInLinkErrors.SecondFactorRequiredCode);
    }

    // -- Redeem on an unconfirmed account that already holds a password (security review 2026-11-21, A1) --
    [Fact]
    public async Task Redeem_OnAnUnconfirmedAccountHoldingAPassword_RevokesSessionsBeforeTheSaveThatConfirmsAndRemovesThePassword()
    {
        var user = new ClearablePasswordUser { Id = TestUserId, Confirmed = false };
        var (sut, mocks) = CreatePasswordAccountRedeemSut(user);

        var calls = new List<string>();
        (bool Confirmed, int HashLength, int SaltLength)? atRevoke = null;
        (bool Confirmed, int HashLength, int SaltLength)? atSave = null;
        mocks.Auth
            .Setup(x => x.RevokeAllSessionsAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                calls.Add("revoke");
                atRevoke = (user.Confirmed, user.PasswordHash.Length, user.PasswordSalt.Length);
            })
            .ReturnsAsync(Result.Success());
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                calls.Add("save");
                atSave = (user.Confirmed, user.PasswordHash.Length, user.PasswordSalt.Length);
            })
            .ReturnsAsync(1);

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.IsSuccess.Should().BeTrue();
        mocks.Auth.Verify(x => x.RevokeAllSessionsAsync(TestUserId, It.IsAny<CancellationToken>()), Times.Once);
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        calls.Should().Equal(["revoke", "save"], "the sessions are revoked before the account save");
        atRevoke.Should().Be((false, 3, 3), "the account is not mutated before the revocation succeeds");
        atSave.Should().Be((true, 0, 0), "the confirmation and the password removal go out in the one account save");
    }

    [Fact]
    public async Task Redeem_OnAnUnconfirmedAccountHoldingAPassword_WhenTheRevocationFails_ChangesNothingAndSavesNothing()
    {
        var user = new ClearablePasswordUser { Id = TestUserId, Confirmed = false };
        var (sut, mocks) = CreatePasswordAccountRedeemSut(user);
        var revokeFailure = Error.NotFound.WithSource("RevokeAllSessionsAsync");
        mocks.Auth
            .Setup(x => x.RevokeAllSessionsAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(revokeFailure));

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Should().Be(revokeFailure);
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        user.Confirmed.Should().BeFalse();
        user.ClearPasswordCalls.Should().Be(0);
        user.PasswordHash.Should().Equal(1, 2, 3);
        user.PasswordSalt.Should().Equal(4, 5, 6);
        mocks.Auth.Verify(
            x => x.SignInVerifiedEmailOwnerAsync(It.IsAny<UserIdentifierType>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Redeem_OnAnUnconfirmedAccountHoldingAPassword_EndsPasswordSignInAndRejectsPriorRefreshTokens()
    {
        // End to end through the real shared authentication workflow: the password that was set on the
        // unconfirmed account signs in before the link is redeemed, and neither it nor the refresh token
        // it minted works afterwards.
        var harness = new SignInHarness<ClearablePasswordUser>();
        var user = new ClearablePasswordUser { Id = TestUserId, Confirmed = false };
        harness.Arrange(user);
        harness.PasswordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns((string password, byte[] hash, byte[] salt) =>
                hash.Length > 0 && salt.Length > 0 && string.Equals(password, "squatter-pw", StringComparison.Ordinal));
        harness.TokenService
            .Setup(x => x.GetPrincipalFromExpiredToken(It.IsAny<string>()))
            .Returns(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(AuthClaimTypes.Subject, TestUserId.ToString(CultureInfo.InvariantCulture))],
                authenticationType: "Test")));

        var before = await harness.Sut.LoginAsync(new LoginRequest(KnownEmail, "squatter-pw"));
        before.IsSuccess.Should().BeTrue("precondition: the password works before the link is redeemed");
        var priorRefreshToken = before.Value.RefreshToken;

        var tokenService = new Mock<ISignInLinkTokenService>();
        tokenService
            .Setup(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new SignInLinkGrant(SignInLinkPurpose.SignIn, null)));
        var redeem = new PasswordAccountRedeemHandler<ClearablePasswordUser>(
            harness.UnitOfWork.Object,
            tokenService.Object,
            harness.Sut,
            Options.Create(Settings(enabled: true)),
            NullLogger.Instance)
        {
            Found = user,
        };

        Result<AuthenticationResponse> redeemed = await redeem.HandleAsync(RedeemCommand());
        redeemed.IsSuccess.Should().BeTrue();
        user.Confirmed.Should().BeTrue();

        Result<AuthenticationResponse> passwordAfter = await harness.Sut.LoginAsync(new LoginRequest(KnownEmail, "squatter-pw"));
        passwordAfter.IsFailure.Should().BeTrue("the password the link did not prove no longer signs in");
        passwordAfter.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidCredentials" && e.Type == ErrorType.Unauthorized,
            "the refusal is the generic invalid-credentials answer");

        Result<AuthenticationResponse> refreshAfter = await harness.Sut.RefreshTokenAsync(new RefreshTokenRequest("expired", priorRefreshToken));
        refreshAfter.IsFailure.Should().BeTrue("a refresh token minted before the redemption is rejected");
    }

    [Fact]
    public async Task Redeem_OnAnUnconfirmedAccountHoldingAPassword_LogsOneExtraInformationLineCarryingOnlyTheAccountId()
    {
        // Baseline: the same redemption on an account with no password.
        var baselineLogger = new CapturingLogger();
        var noPassword = new ClearablePasswordUser { Id = TestUserId, Confirmed = false, PasswordHash = [], PasswordSalt = [] };
        var (baseline, _) = CreatePasswordAccountRedeemSut(noPassword, baselineLogger);
        (await baseline.HandleAsync(RedeemCommand())).IsSuccess.Should().BeTrue();

        var logger = new CapturingLogger();
        var withPassword = new ClearablePasswordUser { Id = TestUserId, Confirmed = false };
        var (sut, _) = CreatePasswordAccountRedeemSut(withPassword, logger);
        (await sut.HandleAsync(RedeemCommand())).IsSuccess.Should().BeTrue();

        var baselineInfo = baselineLogger.Lines.Where(l => l.Level == LogLevel.Information).Select(l => l.Message).ToList();
        var info = logger.Lines.Where(l => l.Level == LogLevel.Information).Select(l => l.Message).ToList();
        info.Should().HaveCount(baselineInfo.Count + 1, "removing the password writes exactly one Information line");
        var extra = info.Except(baselineInfo, StringComparer.Ordinal).Should().ContainSingle().Subject;
        extra.Should().Contain(TestUserId.ToString(CultureInfo.InvariantCulture));
        extra.Should().NotContainEquivalentOf("user@example.com").And.NotContainEquivalentOf("example.com");
        logger.Lines.Should().NotContain(l => l.Message.Contains(KnownEmail, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Redeem_OnAConfirmedAccountHoldingAPassword_KeepsThePasswordAndTheSessions()
    {
        var user = new ClearablePasswordUser { Id = TestUserId, Confirmed = true };
        var (sut, mocks) = CreatePasswordAccountRedeemSut(user);

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.IsSuccess.Should().BeTrue();
        user.PasswordHash.Should().Equal(1, 2, 3);
        user.PasswordSalt.Should().Equal(4, 5, 6);
        mocks.Auth.Verify(
            x => x.RevokeAllSessionsAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a confirmed account's owner already proved the address, so nothing changes");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Redeem_OnAnUnconfirmedAccountWithNoPassword_ConfirmsAndLeavesTheSessionsAlone()
    {
        var user = new ClearablePasswordUser { Id = TestUserId, Confirmed = false, PasswordHash = [], PasswordSalt = [] };
        var (sut, mocks) = CreatePasswordAccountRedeemSut(user);

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.IsSuccess.Should().BeTrue();
        user.Confirmed.Should().BeTrue();
        user.ClearPasswordCalls.Should().Be(0, "an account with no password has nothing to remove");
        mocks.Auth.Verify(
            x => x.RevokeAllSessionsAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "an account with no password keeps today's behavior");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Redeem_OnAnUnconfirmedPasswordAccountWhoseTypeCannotClearIt_IsRefusedAndSavesNothing()
    {
        var user = new SignInTestUser { Id = TestUserId, Confirmed = false };
        var logger = new CapturingLogger();
        var (sut, mocks) = CreatePasswordAccountRedeemSut(user, logger);

        Result<AuthenticationResponse> result = await sut.HandleAsync(RedeemCommand());

        result.Errors.Should().ContainSingle(e => e.Code == SignInLinkErrors.InvalidLinkCode,
            "the refusal is the same generic invalid-link answer every other rejection gets");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        user.Confirmed.Should().BeFalse("nothing is mutated on a refused redemption");
        user.PasswordHash.Should().Equal(1, 2, 3);
        mocks.Auth.Verify(
            x => x.RevokeAllSessionsAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        mocks.Auth.Verify(
            x => x.SignInVerifiedEmailOwnerAsync(It.IsAny<UserIdentifierType>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        logger.Lines.Should().ContainSingle(l => l.Level == LogLevel.Warning, "the fail-closed refusal is logged as a Warning");
    }

    // ── Helpers ──
    private static (PasswordAccountRedeemHandler<TUser> Sut, PasswordAccountMocks<TUser> Mocks) CreatePasswordAccountRedeemSut<TUser>(
        TUser user,
        ILogger? logger = null)
        where TUser : SignInTestUser
    {
        var mocks = new PasswordAccountMocks<TUser>();
        mocks.Repository.Setup(x => x.GetByIdAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        mocks.UnitOfWork.Setup(x => x.GetRepository<TUser, UserIdentifierType>()).Returns(mocks.Repository.Object);
        mocks.UnitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);
        mocks.TokenService
            .Setup(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new SignInLinkGrant(SignInLinkPurpose.SignIn, null)));
        mocks.Auth
            .Setup(x => x.SignInVerifiedEmailOwnerAsync(It.IsAny<UserIdentifierType>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(Issued));
        mocks.Auth
            .Setup(x => x.RevokeAllSessionsAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var sut = new PasswordAccountRedeemHandler<TUser>(
            mocks.UnitOfWork.Object,
            mocks.TokenService.Object,
            mocks.Auth.Object,
            Options.Create(Settings(enabled: true)),
            logger ?? NullLogger.Instance)
        {
            Found = user,
        };

        return (sut, mocks);
    }

    private sealed class PasswordAccountMocks<TUser>
        where TUser : SignInTestUser
    {
        public Mock<IUnitOfWork> UnitOfWork { get; } = new();

        public Mock<IRepository<TUser, UserIdentifierType>> Repository { get; } = new();

        public Mock<ISignInLinkTokenService> TokenService { get; } = new();

        public Mock<IAuthenticationService> Auth { get; } = new();
    }

    private static TestRedeemSignInLinkCommand RedeemCommand(bool acceptedTerms = false) =>
        new(new RedeemSignInLinkRequest(KnownEmail, IssuedToken, acceptedTerms), "10.0.0.1", "agent");

    private static void VerifyNoEmail(HandlerMocks mocks) =>
        mocks.EmailSender.Verify(
            x => x.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);

    private static SignInLinkSettings Settings(bool enabled) => new() { Enabled = enabled, SignInUrl = SignInUrl };

    private static (TestSendSignInLinkHandler Sut, HandlerMocks Mocks) CreateSendSut(bool enabled = true)
    {
        var mocks = new HandlerMocks();
        mocks.TokenService
            .Setup(x => x.IssueAsync(It.IsAny<string>(), It.IsAny<SignInLinkPurpose>(), It.IsAny<SignInLinkProfile?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(IssuedToken));
        mocks.EmailSender
            .Setup(x => x.SendAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string to, string _, string body, bool _, CancellationToken _) =>
            {
                mocks.SentTo = to;
                mocks.SentBody = body;
            })
            .Returns(Task.CompletedTask);

        var sut = new TestSendSignInLinkHandler(
            mocks.UnitOfWork.Object,
            mocks.TokenService.Object,
            mocks.EmailSender.Object,
            mocks.Scheduler.Object,
            Options.Create(Settings(enabled)));

        return (sut, mocks);
    }

    private static (NoAccountSendSignInLinkHandler Sut, HandlerMocks Mocks) CreateNoAccountSut(
        Func<Email, CancellationToken, Task> onNoAccount,
        bool enabled = true)
    {
        var mocks = new HandlerMocks();
        mocks.TokenService
            .Setup(x => x.IssueAsync(It.IsAny<string>(), It.IsAny<SignInLinkPurpose>(), It.IsAny<SignInLinkProfile?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(IssuedToken));
        mocks.EmailSender
            .Setup(x => x.SendAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string to, string _, string body, bool _, CancellationToken _) =>
            {
                mocks.SentTo = to;
                mocks.SentBody = body;
            })
            .Returns(Task.CompletedTask);

        var sut = new NoAccountSendSignInLinkHandler(
            mocks.UnitOfWork.Object,
            mocks.TokenService.Object,
            mocks.EmailSender.Object,
            mocks.Scheduler.Object,
            Options.Create(Settings(enabled)),
            onNoAccount,
            new CapturingLogger());

        return (sut, mocks);
    }

    private static (TestRedeemSignInLinkHandler Sut, HandlerMocks Mocks) CreateRedeemSut(
        ConfirmableUser? user,
        SignInLinkGrant? grant,
        bool enabled = true,
        bool provisions = true)
    {
        var mocks = new HandlerMocks();

        mocks.Repository.Setup(x => x.GetByIdAsync(TestUserId, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        mocks.UnitOfWork.Setup(x => x.GetRepository<ConfirmableUser, UserIdentifierType>()).Returns(mocks.Repository.Object);
        mocks.UnitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        mocks.TokenService
            .Setup(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(grant is null
                ? Result.Failure<SignInLinkGrant>(SignInLinkErrors.InvalidLink())
                : Result.Success(grant));

        mocks.Auth
            .Setup(x => x.SignInVerifiedEmailOwnerAsync(It.IsAny<UserIdentifierType>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(Issued));

        var sut = new TestRedeemSignInLinkHandler(
            mocks.UnitOfWork.Object,
            mocks.TokenService.Object,
            mocks.Auth.Object,
            Options.Create(Settings(enabled)))
        {
            Found = user,
            Provisions = provisions,
        };

        return (sut, mocks);
    }

    private sealed class HandlerMocks
    {
        public HandlerMocks() =>
            Scheduler
                .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
                .Callback<IInternalCommand, DateTimeOffset?, CancellationToken>((command, _, _) => Scheduled.Add(command))
                .ReturnsAsync(Result.Success(Guid.NewGuid()));

        public Mock<IUnitOfWork> UnitOfWork { get; } = new();

        public Mock<IRepository<ConfirmableUser, UserIdentifierType>> Repository { get; } = new();

        public Mock<ISignInLinkTokenService> TokenService { get; } = new();

        public Mock<IEmailSender> EmailSender { get; } = new();

        public Mock<IInternalCommandScheduler> Scheduler { get; } = new();

        public List<IInternalCommand> Scheduled { get; } = [];

        public Mock<IAuthenticationService> Auth { get; } = new();

        public string? SentTo { get; set; }

        public string? SentBody { get; set; }
    }
}

/// <summary>
/// An account type that holds a password and can remove it (the opt-in <see cref="IPasswordClearableUser"/>),
/// moving to the empty hash and salt an external-login account carries.
/// </summary>
public sealed class ClearablePasswordUser : SignInTestUser, IPasswordClearableUser
{
    /// <summary>How many times the workflow removed the password.</summary>
    public int ClearPasswordCalls { get; private set; }

    /// <inheritdoc />
    public Result ClearPassword()
    {
        ClearPasswordCalls++;
        PasswordHash = [];
        PasswordSalt = [];
        return Result.Success();
    }
}

/// <summary>
/// A redeem handler generic over the aggregate, so the password-holding account shapes can be
/// driven through the shared workflow.
/// </summary>
/// <typeparam name="TUser">The aggregate.</typeparam>
public sealed class PasswordAccountRedeemHandler<TUser>(
    IUnitOfWork unitOfWork,
    ISignInLinkTokenService tokenService,
    IAuthenticationService authenticationService,
    IOptions<SignInLinkSettings> settings,
    ILogger logger)
    : RedeemSignInLinkHandlerBase<TUser, TestRedeemSignInLinkCommand>(
        unitOfWork, tokenService, authenticationService, settings, logger)
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IEmailIdentifiedUser
{
    /// <summary>The account the lookup hook resolves.</summary>
    public TUser? Found
    {
        get => Lookup.Found;
        set => Lookup.Found = value;
    }

    /// <summary>The framework\'s by-address read, as the workflow performed it.</summary>
    public UserLookupStub<TUser> Lookup { get; } = UserLookupStub.Wire<TUser>(unitOfWork);
}

/// <summary>App-side send-sign-in-link command shape.</summary>
public sealed record TestSendSignInLinkCommand(SendSignInLinkRequest Request)
    : ICommandWithRequest<SendSignInLinkRequest>, IInternalCommand;

/// <summary>App-side redeem-sign-in-link command shape.</summary>
public sealed record TestRedeemSignInLinkCommand(RedeemSignInLinkRequest Request, string? IpAddress, string? UserAgent)
    : IRedeemSignInLinkCommand;

/// <summary>Concrete subclass standing in for an app's <c>SendSignInLinkHandler</c>.</summary>
public sealed class TestSendSignInLinkHandler(
    IUnitOfWork unitOfWork,
    ISignInLinkTokenService tokenService,
    IEmailSender emailSender,
    IInternalCommandScheduler scheduler,
    IOptions<SignInLinkSettings> settings)
    : SendSignInLinkHandlerBase<ConfirmableUser, TestSendSignInLinkCommand>(
        unitOfWork, tokenService, emailSender, scheduler, settings, NullLogger.Instance)
{
    /// <summary>Runs the command as the internal-command processor does (the durable path).</summary>
    public async Task<Result> HandleDurablyAsync(TestSendSignInLinkCommand command)
    {
        using (InternalCommandExecution.Begin())
        {
            return await HandleAsync(command);
        }
    }

    /// <summary>The account the lookup hook resolves, or <see langword="null"/> for an unknown address.</summary>
    public ConfirmableUser? Found
    {
        get => Lookup.Found;
        set => Lookup.Found = value;
    }

    /// <summary>How many times the app lookup hook ran.</summary>
    public int LookupCount => Lookup.LookupCount;

    /// <summary>The framework\'s by-address read, as the workflow performed it.</summary>
    public UserLookupStub<ConfirmableUser> Lookup { get; } = UserLookupStub.Wire<ConfirmableUser>(unitOfWork);
}

/// <summary>
/// A send handler that overrides the no-account extension point (an app re-issuing a pending
/// invitation) and records every log line.
/// </summary>
public sealed class NoAccountSendSignInLinkHandler(
    IUnitOfWork unitOfWork,
    ISignInLinkTokenService tokenService,
    IEmailSender emailSender,
    IInternalCommandScheduler scheduler,
    IOptions<SignInLinkSettings> settings,
    Func<Email, CancellationToken, Task> onNoAccount,
    CapturingLogger log)
    : SendSignInLinkHandlerBase<ConfirmableUser, TestSendSignInLinkCommand>(
        unitOfWork, tokenService, emailSender, scheduler, settings, log)
{
    /// <summary>Runs the command as the internal-command processor does (the durable path).</summary>
    public async Task<Result> HandleDurablyAsync(TestSendSignInLinkCommand command)
    {
        using (InternalCommandExecution.Begin())
        {
            return await HandleAsync(command);
        }
    }

    private readonly List<string> _noAccountCalls = [];

    /// <summary>Every log line this handler wrote.</summary>
    public CapturingLogger Log { get; } = log;

    /// <summary>The account the lookup hook resolves, or <see langword="null"/> for an unknown address.</summary>
    public ConfirmableUser? Found
    {
        get => Lookup.Found;
        set => Lookup.Found = value;
    }

    /// <summary>The address each call of the extension point received.</summary>
    public IReadOnlyList<string> NoAccountCalls => _noAccountCalls;

    /// <summary>The framework\'s by-address read, as the workflow performed it.</summary>
    public UserLookupStub<ConfirmableUser> Lookup { get; } = UserLookupStub.Wire<ConfirmableUser>(unitOfWork);

    protected override Task OnNoAccountAsync(Email email, CancellationToken cancellationToken)
    {
        _noAccountCalls.Add(email.Value);
        return onNoAccount(email, cancellationToken);
    }
}

/// <summary>Concrete subclass standing in for an app's <c>RedeemSignInLinkHandler</c>.</summary>
public sealed class TestRedeemSignInLinkHandler(
    IUnitOfWork unitOfWork,
    ISignInLinkTokenService tokenService,
    IAuthenticationService authenticationService,
    IOptions<SignInLinkSettings> settings)
    : RedeemSignInLinkHandlerBase<ConfirmableUser, TestRedeemSignInLinkCommand>(
        unitOfWork, tokenService, authenticationService, settings, NullLogger.Instance)
{
    /// <summary>The account the lookup hook resolves, or <see langword="null"/> for an address with none.</summary>
    public ConfirmableUser? Found
    {
        get => Lookup.Found;
        set => Lookup.Found = value;
    }

    /// <summary>Whether the provisioning hook creates an account (true) or defers to the base (false).</summary>
    public bool Provisions { get; set; } = true;

    /// <summary>How many times the app lookup hook ran.</summary>
    public int LookupCount => Lookup.LookupCount;

    /// <summary>How many times the provisioning hook ran.</summary>
    public int ProvisionCount { get; private set; }

    /// <summary>The request the provisioning hook last saw.</summary>
    public RedeemSignInLinkRequest? LastProvisionRequest { get; private set; }

    /// <summary>The account the provisioning hook created.</summary>
    public ConfirmableUser? Provisioned { get; private set; }

    /// <summary>How many times the post-provisioning hook ran.</summary>
    public int ProvisionedHookCount { get; private set; }

    /// <summary>How many times the ownership-proved hook ran.</summary>
    public int OwnershipProvedCount { get; private set; }

    /// <summary>What the ownership-proved hook was told about this redemption's confirmation.</summary>
    public bool? LastConfirmedByThisRedemption { get; private set; }

    /// <summary>The framework\'s by-address read, as the workflow performed it.</summary>
    public UserLookupStub<ConfirmableUser> Lookup { get; } = UserLookupStub.Wire<ConfirmableUser>(unitOfWork);

    protected override Result<ConfirmableUser> ProvisionUser(Email email, SignInLinkProfile profile, RedeemSignInLinkRequest request)
    {
        ProvisionCount++;
        LastProvisionRequest = request;
        if (!Provisions)
        {
            return base.ProvisionUser(email, profile, request);
        }

        Provisioned = new ConfirmableUser { Id = 99, Confirmed = false };
        return Result.Success(Provisioned);
    }

    protected override Task OnUserProvisionedAsync(ConfirmableUser user, CancellationToken cancellationToken)
    {
        ProvisionedHookCount++;
        return Task.CompletedTask;
    }

    protected override Task OnEmailOwnershipProvedAsync(
        ConfirmableUser user,
        SignInLinkGrant grant,
        bool confirmedByThisRedemption,
        CancellationToken cancellationToken)
    {
        OwnershipProvedCount++;
        LastConfirmedByThisRedemption = confirmedByThisRedemption;
        return Task.CompletedTask;
    }
}
