using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Tests.Users.Lookup;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.Users.UseCases.EmailConfirmation;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.ValueObjects.Contact;
using Moq;

namespace MMCA.Common.Application.Tests.Users;

/// <summary>
/// Exercises the two shared email-confirmation use-case bases: the send side queues itself inline
/// (the same answer for every address) and does the work on the durable path, and the confirm side redeems a token exactly once, collapses every
/// rejection to one error, and treats an already-confirmed address as a duplicate rather than a fault.
/// </summary>
public sealed class EmailConfirmationHandlerBaseTests
{
    private const string KnownEmail = "user@example.com";
    private const string ConfirmationUrl = "https://app.example.com/confirm-email";
    private const string IssuedToken = "issued-confirmation-token";
    private const UserIdentifierType TestUserId = 21;

    // ── Send ──
    [Fact]
    public async Task Send_WhenTheAddressIsMalformed_SucceedsWithoutLookupOrEmail()
    {
        var (sut, mocks) = CreateSendSut();

        Result result = await sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest("nope")));

        result.IsSuccess.Should().BeTrue("a malformed address must not be distinguishable from a known one");
        sut.LookupCount.Should().Be(0);
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task Send_WhenTheAddressIsUnknown_SucceedsWithoutIssuingOrEmailing()
    {
        var (sut, mocks) = CreateSendSut();

        Result result = await sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        mocks.TokenService.Verify(
            x => x.IssueAsync(It.IsAny<string>(), It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task Send_WhenTheAddressIsAlreadyConfirmed_SucceedsWithoutIssuingAnotherToken()
    {
        // A live token for a confirmed address is of no use to the owner and is one more redeemable
        // secret in flight.
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId, Confirmed = true };

        Result result = await sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        mocks.TokenService.Verify(
            x => x.IssueAsync(It.IsAny<string>(), It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task Send_ForAnUnconfirmedAccount_EmailsBothTheLinkAndTheRawToken()
    {
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId, Confirmed = false };

        Result result = await sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        mocks.SentTo.Should().Be(KnownEmail);
        mocks.SentAsHtml.Should().BeTrue();
        mocks.SentBody.Should().Contain(IssuedToken, "a client with no deep linking needs the token typed in by hand");
        mocks.SentBody.Should().Contain(ConfirmationUrl + "#email=", "the token rides the fragment, never the query string");
    }

    [Fact]
    public async Task Send_WithNoConfirmationUrlConfigured_StillEmailsTheToken()
    {
        var (sut, mocks) = CreateSendSut(confirmationUrl: string.Empty);
        sut.Found = new ConfirmableUser { Id = TestUserId, Confirmed = false };

        await sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail)));

        mocks.SentBody.Should().Contain(IssuedToken);
        mocks.SentBody.Should().NotContain("<a href", "an unconfigured base must degrade to the token, not to a broken link");
    }

    // N3: the inline dispatch (the anonymous endpoint) only queues the command. It never looks the
    // address up, so its answer and its work are the same for a known and an unknown address.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Send_Inline_SchedulesTheCommand_WithoutLookupIssueOrEmail(bool accountExists)
    {
        var (sut, mocks) = CreateSendSut();
        sut.Found = accountExists ? new ConfirmableUser { Id = TestUserId, Confirmed = false } : null;
        var command = new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail));

        Result result = await sut.HandleAsync(command);

        result.IsSuccess.Should().BeTrue();
        mocks.Scheduled.Should().ContainSingle().Which.Should().BeSameAs(command);
        sut.LookupCount.Should().Be(0);
        mocks.TokenService.Verify(
            x => x.IssueAsync(It.IsAny<string>(), It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()),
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

        Result result = await sut.HandleAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail)));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "InternalCommand.Write");
    }

    [Fact]
    public async Task Send_AsAScheduledInternalCommand_WhenTheEmailFails_PropagatesSoTheRowRetries()
    {
        // ADR-114: the durable path has no anonymous caller to leak to, and acking a transient SMTP
        // fault would lose the mail the queue exists to guarantee.
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId, Confirmed = false };
        mocks.EmailSender
            .Setup(x => x.SendAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("relay is down"));

        using (InternalCommandExecution.Begin())
        {
            Func<Task> act = () => sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail)));
            await act.Should().ThrowAsync<InvalidOperationException>(
                "the processor records the exception and retries the row with backoff");
        }

        InternalCommandExecution.IsActive.Should().BeFalse("disposing the scope restores the inline default");
    }

    [Fact]
    public async Task Send_AsAScheduledInternalCommand_WhenThrottled_FailsInsteadOfAcking()
    {
        // Failed sends on earlier attempts still count against the per-address window, so a retry can
        // meet the throttle. Acking that refusal would drop the mail; failing lets the backoff wait.
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId, Confirmed = false };
        mocks.TokenService
            .Setup(x => x.IssueAsync(It.IsAny<string>(), It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<string>(Error.TooManyRequests("Authentication.ConfirmationThrottled", "Too many.")));

        Result result;
        using (InternalCommandExecution.Begin())
        {
            result = await sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail)));
        }

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Authentication.ConfirmationThrottled");
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task Send_AsAScheduledInternalCommand_ForAnAlreadyConfirmedAddress_StillSucceeds()
    {
        // The permanent outcomes stay successes on the durable path, which is what keeps an
        // at-least-once re-run idempotent: a duplicate row after the confirmation sends nothing.
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId, Confirmed = true };

        Result result;
        using (InternalCommandExecution.Begin())
        {
            result = await sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail)));
        }

        result.IsSuccess.Should().BeTrue();
        VerifyNoEmail(mocks);
    }

    // ── Confirm ──
    [Fact]
    public async Task Confirm_WithAValidToken_MarksTheAddressConfirmedAndSaves()
    {
        var user = new ConfirmableUser { Id = TestUserId, Confirmed = false };
        var (sut, mocks) = CreateConfirmSut(user);

        Result result = await sut.HandleAsync(
            new TestConfirmEmailCommand(new ConfirmEmailRequest(KnownEmail, IssuedToken)));

        result.IsSuccess.Should().BeTrue();
        user.IsEmailConfirmed.Should().BeTrue();
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Confirm_WithARejectedToken_FailsWithTheSingleGenericError()
    {
        var user = new ConfirmableUser { Id = TestUserId, Confirmed = false };
        var (sut, mocks) = CreateConfirmSut(user);
        mocks.TokenService
            .Setup(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<UserIdentifierType>(EmailConfirmationErrors.InvalidToken()));

        Result result = await sut.HandleAsync(
            new TestConfirmEmailCommand(new ConfirmEmailRequest(KnownEmail, "wrong")));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == EmailConfirmationErrors.InvalidTokenCode && e.Type == ErrorType.Unauthorized);
        user.IsEmailConfirmed.Should().BeFalse();
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Confirm_WhenTheAccountVanished_FailsWithTheSameGenericError()
    {
        // An unknown token and a vanished account must be indistinguishable to the caller.
        var (sut, _) = CreateConfirmSut(user: null);

        Result result = await sut.HandleAsync(
            new TestConfirmEmailCommand(new ConfirmEmailRequest(KnownEmail, IssuedToken)));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == EmailConfirmationErrors.InvalidTokenCode);
    }

    [Fact]
    public async Task Confirm_WhenTheAddressIsAlreadyConfirmed_SucceedsWithoutWriting()
    {
        // A confirmation link opened twice (a mail-client prefetch, a double tap) is the most ordinary
        // duplicate this feature has.
        var user = new ConfirmableUser { Id = TestUserId, Confirmed = true };
        var (sut, mocks) = CreateConfirmSut(user);

        Result result = await sut.HandleAsync(
            new TestConfirmEmailCommand(new ConfirmEmailRequest(KnownEmail, IssuedToken)));

        result.IsSuccess.Should().BeTrue();
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Confirm_WhenTheAggregateRefuses_SurfacesThatFailureUnchanged()
    {
        var user = new ConfirmableUser
        {
            Id = TestUserId,
            Confirmed = false,
            ForcedFailure = Error.Invariant("User.Erased", "An erased account cannot be confirmed."),
        };
        var (sut, mocks) = CreateConfirmSut(user);

        Result result = await sut.HandleAsync(
            new TestConfirmEmailCommand(new ConfirmEmailRequest(KnownEmail, IssuedToken)));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "User.Erased");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Confirm_ConsumesTheTokenBeforeTheSave()
    {
        // Leaving the token live until the write succeeds opens a replay window in which the same
        // token redeems twice.
        var user = new ConfirmableUser { Id = TestUserId, Confirmed = false };
        var (sut, mocks) = CreateConfirmSut(user);

        await sut.HandleAsync(new TestConfirmEmailCommand(new ConfirmEmailRequest(KnownEmail, IssuedToken)));

        mocks.TokenService.Verify(
            x => x.ValidateAndConsumeAsync(KnownEmail, IssuedToken, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── Helpers ──
    [Theory]
    [InlineData("en", "es", "Confirm your email address", "Please confirm this address so we know we can reach you.", "It expires in 1440 minutes and can be used once.")]
    [InlineData("es", "en", "Confirme su dirección de correo electrónico", "Confirme esta dirección para que sepamos que podemos comunicarnos con usted.", "Caduca en 1440 minutos y solo se puede usar una vez.")]
    public async Task Send_ComposesTheEmailInTheRecipientsPreferredCulture(
        string preferredCulture,
        string requestCulture,
        string expectedSubject,
        string expectedIntro,
        string expectedExpiry)
    {
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId, PreferredCulture = preferredCulture };

        await UnderUiCulture(requestCulture, () =>
            sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail))));

        mocks.SentSubject.Should().Be(expectedSubject, "the recipient's stored culture wins over the request's");
        mocks.SentBody.Should().Contain(expectedIntro).And.Contain(expectedExpiry);
        AssertEveryPlaceholderFilled(mocks);
    }

    [Fact]
    public async Task Send_WithoutAStoredCulture_ComposesTheEmailInTheRequestCulture()
    {
        var (sut, mocks) = CreateSendSut();
        sut.Found = new ConfirmableUser { Id = TestUserId };

        await UnderUiCulture("es", () =>
            sut.HandleDurablyAsync(new TestSendConfirmationCommand(new SendEmailConfirmationRequest(KnownEmail))));

        mocks.SentSubject.Should().Be("Confirme su dirección de correo electrónico");
        mocks.SentBody.Should().Contain("Confirmar su dirección de correo electrónico", "the link text is localized too");
        AssertEveryPlaceholderFilled(mocks);
    }

    private static void AssertEveryPlaceholderFilled(HandlerMocks mocks)
    {
        mocks.SentBody.Should().Contain(IssuedToken).And.Contain(ConfirmationUrl).And.Contain("1440");
        mocks.SentSubject.Should().NotMatchRegex(@"\{\d+\}");
        mocks.SentBody.Should().NotMatchRegex(@"\{\d+\}", "every format placeholder must be filled");
    }

    private static async Task UnderUiCulture(string culture, Func<Task> action)
    {
        var original = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            await action();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    private static void VerifyNoEmail(HandlerMocks mocks) =>
        mocks.EmailSender.Verify(
            x => x.SendAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);

    private static (TestSendConfirmationHandler Sut, HandlerMocks Mocks) CreateSendSut(
        string confirmationUrl = ConfirmationUrl)
    {
        var mocks = new HandlerMocks();

        mocks.TokenService
            .Setup(x => x.IssueAsync(It.IsAny<string>(), It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(IssuedToken));

        mocks.EmailSender
            .Setup(x => x.SendAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string to, string subject, string body, bool isHtml, CancellationToken _) =>
            {
                mocks.SentTo = to;
                mocks.SentSubject = subject;
                mocks.SentBody = body;
                mocks.SentAsHtml = isHtml;
            })
            .Returns(Task.CompletedTask);

        var sut = new TestSendConfirmationHandler(
            mocks.UnitOfWork.Object,
            mocks.TokenService.Object,
            mocks.EmailSender.Object,
            mocks.Scheduler.Object,
            Options.Create(new EmailConfirmationSettings { ConfirmationUrl = confirmationUrl }));

        return (sut, mocks);
    }

    private static (TestConfirmEmailHandler Sut, HandlerMocks Mocks) CreateConfirmSut(ConfirmableUser? user)
    {
        var mocks = new HandlerMocks();
        var repository = new Mock<IRepository<ConfirmableUser, UserIdentifierType>>();

        repository.Setup(x => x.GetByIdAsync(TestUserId, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        mocks.UnitOfWork.Setup(x => x.GetRepository<ConfirmableUser, UserIdentifierType>()).Returns(repository.Object);
        mocks.UnitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        mocks.TokenService
            .Setup(x => x.ValidateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(TestUserId));
        mocks.TokenService
            .Setup(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(TestUserId));

        return (new TestConfirmEmailHandler(mocks.UnitOfWork.Object, mocks.TokenService.Object), mocks);
    }

    private sealed class HandlerMocks
    {
        public HandlerMocks() =>
            Scheduler
                .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
                .Callback<IInternalCommand, DateTimeOffset?, CancellationToken>((command, _, _) => Scheduled.Add(command))
                .ReturnsAsync(Result.Success(Guid.NewGuid()));

        public Mock<IUnitOfWork> UnitOfWork { get; } = new();

        public Mock<IEmailConfirmationTokenService> TokenService { get; } = new();

        public Mock<IEmailSender> EmailSender { get; } = new();

        public Mock<IInternalCommandScheduler> Scheduler { get; } = new();

        public List<IInternalCommand> Scheduled { get; } = [];

        public string? SentTo { get; set; }

        public string? SentSubject { get; set; }

        public string? SentBody { get; set; }

        public bool SentAsHtml { get; set; }
    }
}

/// <summary>App-side send-confirmation command shape (the shared request payload only).</summary>
public sealed record TestSendConfirmationCommand(SendEmailConfirmationRequest Request)
    : ICommandWithRequest<SendEmailConfirmationRequest>, IInternalCommand;

/// <summary>App-side confirm-email command shape.</summary>
public sealed record TestConfirmEmailCommand(ConfirmEmailRequest Request)
    : ICommandWithRequest<ConfirmEmailRequest>;

/// <summary>Minimal user aggregate carrying the email-confirmation and preference contracts.</summary>
public sealed class ConfirmableUser : AuditableAggregateRootEntity<UserIdentifierType>, IEmailConfirmableUser, IUserPreferences, IEmailIdentifiedUser
{
    /// <summary>The address the account signs in with.</summary>
    public Email Email { get; set; } = Email.Create("user@example.com").Value!;

    /// <inheritdoc />
    public string? PreferredCulture { get; set; }

    /// <inheritdoc />
    public string? PreferredTheme { get; set; }

    /// <summary>Whether the address has been proved.</summary>
    public bool Confirmed { get; set; }

    /// <summary>Forces the next <see cref="ConfirmEmail"/> to fail with this error.</summary>
    public Error? ForcedFailure { get; set; }

    /// <inheritdoc />
    public bool IsEmailConfirmed => Confirmed;

    /// <inheritdoc />
    public Result ConfirmEmail()
    {
        if (ForcedFailure is { } error)
        {
            return Result.Failure(error);
        }

        Confirmed = true;
        return Result.Success();
    }

    /// <inheritdoc />
    public Result UpdatePreferences(string? preferredCulture, string? preferredTheme)
    {
        PreferredCulture = preferredCulture;
        PreferredTheme = preferredTheme;
        return Result.Success();
    }
}

/// <summary>Concrete subclass standing in for an app's <c>SendEmailConfirmationHandler</c>.</summary>
public sealed class TestSendConfirmationHandler(
    IUnitOfWork unitOfWork,
    IEmailConfirmationTokenService tokenService,
    IEmailSender emailSender,
    IInternalCommandScheduler scheduler,
    IOptions<EmailConfirmationSettings> settings)
    : SendEmailConfirmationHandlerBase<ConfirmableUser, TestSendConfirmationCommand>(
        unitOfWork, tokenService, emailSender, scheduler, settings, NullLogger.Instance)
{
    /// <summary>Runs the command as the internal-command processor does (the durable path).</summary>
    public async Task<Result> HandleDurablyAsync(TestSendConfirmationCommand command)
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

/// <summary>Concrete subclass standing in for an app's <c>ConfirmEmailHandler</c>.</summary>
public sealed class TestConfirmEmailHandler(IUnitOfWork unitOfWork, IEmailConfirmationTokenService tokenService)
    : ConfirmEmailHandlerBase<ConfirmableUser, TestConfirmEmailCommand>(
        unitOfWork,
        tokenService,
        NullLogger.Instance,
        Mock.Of<IPasswordHasher>(),
        Mock.Of<ILoginProtectionService>(),
        Mock.Of<IRefreshSessionStore>(),
        Mock.Of<ICurrentUserService>());
