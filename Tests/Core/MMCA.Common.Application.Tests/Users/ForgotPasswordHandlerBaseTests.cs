using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Tests.Users.Lookup;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.Users.UseCases.ForgotPassword;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using Moq;

namespace MMCA.Common.Application.Tests.Users;

/// <summary>
/// Exercises the shared forgot-password workflow: the inline dispatch only queues the command (the
/// same answer for every address); on the durable path a malformed address, an unknown address and a
/// throttled request complete without an email, a failed send propagates, and the email that IS sent
/// carries both the prefilled link and the raw token.
/// </summary>
public sealed class ForgotPasswordHandlerBaseTests
{
    private const string KnownEmail = "user@example.com";
    private const string ResetUrl = "https://app.example.com/reset-password";
    private const string IssuedToken = "issued-token-value";

    [Fact]
    public async Task HandleAsync_WhenEmailMalformed_ReturnsSuccessWithoutLookupIssueOrEmail()
    {
        var (sut, mocks) = CreateSut();

        Result result = await sut.HandleDurablyAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest("not-an-email")));

        result.IsSuccess.Should().BeTrue("a malformed address must not be distinguishable from a known one");
        sut.LookupCount.Should().Be(0);
        mocks.TokenService.Verify(
            x => x.IssueAsync(It.IsAny<string>(), It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task HandleAsync_WhenEmailUnknown_ReturnsSuccessWithoutIssuingOrEmailing()
    {
        var (sut, mocks) = CreateSut();

        Result result = await sut.HandleDurablyAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        sut.LookupCount.Should().Be(1);
        mocks.TokenService.Verify(
            x => x.IssueAsync(It.IsAny<string>(), It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task HandleAsync_WhenEmailKnown_SendsHtmlEmailCarryingBothLinkAndToken()
    {
        var (sut, mocks) = CreateSut();
        sut.Found = new TestIdentityUser { Id = 7 };

        Result result = await sut.HandleDurablyAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest("User@Example.com")));

        result.IsSuccess.Should().BeTrue();
        mocks.TokenService.Verify(
            x => x.IssueAsync(KnownEmail, 7, It.IsAny<CancellationToken>()),
            Times.Once,
            "the token is issued against the normalized address and the resolved account");

        mocks.SentTo.Should().Be(KnownEmail);
        mocks.SentAsHtml.Should().BeTrue();
        mocks.SentBody.Should().Contain(IssuedToken, "the raw token must be usable without the link (MAUI head)");
        mocks.SentBody.Should().Contain(ResetUrl);
        mocks.SentBody.Should().Contain("email=user%40example.com");
        mocks.SentBody.Should().Contain($"token={IssuedToken}");
    }

    [Fact]
    public async Task HandleAsync_PutsTheAddressAndTokenInTheUrlFragment_NotTheQueryString()
    {
        var (sut, mocks) = CreateSut();
        sut.Found = new TestIdentityUser { Id = 7 };

        await sut.HandleDurablyAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest("User@Example.com")));

        mocks.SentBody.Should().Contain(
            $"{ResetUrl}#email=user%40example.com&amp;token={IssuedToken}",
            "a fragment is never sent to a server, so the live token stays out of ingress access logs, "
            + "out of request telemetry, and out of any Referer the reset page emits");
        mocks.SentBody.Should().NotContain(
            $"{ResetUrl}?",
            "a query string would put the single-use token into every log on the path");
    }

    [Fact]
    public async Task HandleAsync_WhenResetUrlNotConfigured_StillEmailsTheTokenAlone()
    {
        var (sut, mocks) = CreateSut(resetUrl: string.Empty);
        sut.Found = new TestIdentityUser { Id = 7 };

        Result result = await sut.HandleDurablyAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue();
        mocks.SentBody.Should().Contain(IssuedToken);
        mocks.SentBody.Should().NotContain("<a href", "an unconfigured host must not ship a broken link");
    }

    [Fact]
    public async Task HandleAsync_WhenIssueThrottled_ReturnsSuccessWithoutEmailing()
    {
        var (sut, mocks) = CreateSut();
        sut.Found = new TestIdentityUser { Id = 7 };
        mocks.TokenService
            .Setup(x => x.IssueAsync(It.IsAny<string>(), It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<string>(
                Error.TooManyRequests("Auth.ResetThrottled", "Too many password reset requests.")));

        Result result = await sut.HandleDurablyAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest(KnownEmail)));

        result.IsSuccess.Should().BeTrue("a throttled request must look exactly like an accepted one");
        VerifyNoEmail(mocks);
    }

    [Fact]
    public async Task HandleAsync_OnTheDurablePath_WhenSendThrows_PropagatesSoTheRowRetries()
    {
        // N3: the send runs as a scheduled internal command, where there is no caller to leak to and
        // acking an SMTP fault would lose the mail.
        var (sut, mocks) = CreateSut();
        sut.Found = new TestIdentityUser { Id = 7 };
        mocks.EmailSender
            .Setup(x => x.SendAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("smtp down"));

        Func<Task> act = () => sut.HandleDurablyAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest(KnownEmail)));

        await act.Should().ThrowAsync<InvalidOperationException>("the processor records the exception and retries the row");
    }

    // N3: the inline dispatch (the anonymous endpoint) only queues the command. It never looks the
    // address up, so its answer and its work are the same for a known and an unknown address.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_Inline_SchedulesTheCommand_WithoutLookupIssueOrEmail(bool accountExists)
    {
        var (sut, mocks) = CreateSut();
        sut.Found = accountExists ? new TestIdentityUser { Id = 7 } : null;
        var command = new TestForgotPasswordCommand(new ForgotPasswordRequest(KnownEmail));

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
    public async Task HandleAsync_Inline_WhenTheCommandCannotBeScheduled_ReturnsTheFailure()
    {
        // A queue write failure does not depend on the address, so returning it is no oracle.
        var (sut, mocks) = CreateSut();
        mocks.Scheduler
            .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<Guid>(Error.Unexpected("InternalCommand.Write", "row could not be written")));

        Result result = await sut.HandleAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest(KnownEmail)));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "InternalCommand.Write");
    }

    [Theory]
    [InlineData("en", "es", "Reset your password", "We received a request to reset your password.", "It expires in 30 minutes and can be used once.")]
    [InlineData("es", "en", "Restablezca su contraseña", "Recibimos una solicitud para restablecer su contraseña.", "Caduca en 30 minutos y solo se puede usar una vez.")]
    public async Task HandleAsync_ComposesTheEmailInTheRecipientsPreferredCulture(
        string preferredCulture,
        string requestCulture,
        string expectedSubject,
        string expectedIntro,
        string expectedExpiry)
    {
        var (sut, mocks) = CreateSut();
        var user = new TestIdentityUser { Id = 7 };
        user.SeedPreferences(preferredCulture, theme: null);
        sut.Found = user;

        await UnderUiCulture(requestCulture, () =>
            sut.HandleDurablyAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest(KnownEmail))));

        mocks.SentSubject.Should().Be(expectedSubject, "the recipient's stored culture wins over the request's");
        mocks.SentBody.Should().Contain(expectedIntro).And.Contain(expectedExpiry);
        AssertEveryPlaceholderFilled(mocks);
    }

    [Fact]
    public async Task HandleAsync_WithoutAStoredCulture_ComposesTheEmailInTheCultureTheCommandRunsIn()
    {
        // That the queue runs the command in the REQUEST's culture is InternalCommandUiCultureTests'
        // subject: this test alone could not see it lost between the two (run 26, U-22).
        var (sut, mocks) = CreateSut();
        sut.Found = new TestIdentityUser { Id = 7 };

        await UnderUiCulture("es", () =>
            sut.HandleDurablyAsync(new TestForgotPasswordCommand(new ForgotPasswordRequest(KnownEmail))));

        mocks.SentSubject.Should().Be("Restablezca su contraseña");
        mocks.SentBody.Should().Contain("Restablecer su contraseña", "the link text is localized too");
        AssertEveryPlaceholderFilled(mocks);
    }

    private static void AssertEveryPlaceholderFilled(HandlerMocks mocks)
    {
        mocks.SentBody.Should().Contain(IssuedToken).And.Contain(ResetUrl).And.Contain("30");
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
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Never);

    private sealed class HandlerMocks
    {
        public HandlerMocks() =>
            Scheduler
                .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
                .Callback<IInternalCommand, DateTimeOffset?, CancellationToken>((command, _, _) => Scheduled.Add(command))
                .ReturnsAsync(Result.Success(Guid.NewGuid()));

        public Mock<IUnitOfWork> UnitOfWork { get; } = new();

        public Mock<IPasswordResetTokenService> TokenService { get; } = new();

        public Mock<IEmailSender> EmailSender { get; } = new();

        public Mock<IInternalCommandScheduler> Scheduler { get; } = new();

        public List<IInternalCommand> Scheduled { get; } = [];

        public string? SentTo { get; set; }

        public string? SentSubject { get; set; }

        public string? SentBody { get; set; }

        public bool SentAsHtml { get; set; }
    }

    private static (TestForgotPasswordHandler Sut, HandlerMocks Mocks) CreateSut(string resetUrl = ResetUrl)
    {
        var mocks = new HandlerMocks();

        mocks.TokenService
            .Setup(x => x.IssueAsync(It.IsAny<string>(), It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(IssuedToken));

        mocks.EmailSender
            .Setup(x => x.SendAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Callback((string to, string subject, string body, bool isHtml, CancellationToken _) =>
            {
                mocks.SentTo = to;
                mocks.SentSubject = subject;
                mocks.SentBody = body;
                mocks.SentAsHtml = isHtml;
            })
            .Returns(Task.CompletedTask);

        var settings = Options.Create(new PasswordResetSettings { ResetUrl = resetUrl });
        var sut = new TestForgotPasswordHandler(
            mocks.UnitOfWork.Object,
            mocks.TokenService.Object,
            mocks.EmailSender.Object,
            mocks.Scheduler.Object,
            settings);

        return (sut, mocks);
    }
}

/// <summary>App-side forgot-password command shape (the shared request payload only).</summary>
public sealed record TestForgotPasswordCommand(ForgotPasswordRequest Request)
    : ICommandWithRequest<ForgotPasswordRequest>, IInternalCommand;

/// <summary>Concrete subclass standing in for an app's <c>ForgotPasswordHandler</c>.</summary>
public sealed class TestForgotPasswordHandler(
    IUnitOfWork unitOfWork,
    IPasswordResetTokenService tokenService,
    IEmailSender emailSender,
    IInternalCommandScheduler scheduler,
    IOptions<PasswordResetSettings> settings)
    : ForgotPasswordHandlerBase<TestIdentityUser, TestForgotPasswordCommand>(
        unitOfWork, tokenService, emailSender, scheduler, settings, NullLogger.Instance)
{
    /// <summary>Runs the command as the internal-command processor does (the durable path).</summary>
    public async Task<Result> HandleDurablyAsync(TestForgotPasswordCommand command)
    {
        using (InternalCommandExecution.Begin())
        {
            return await HandleAsync(command);
        }
    }

    /// <summary>The account the lookup hook resolves, or <see langword="null"/> for an unknown address.</summary>
    public TestIdentityUser? Found
    {
        get => Lookup.Found;
        set => Lookup.Found = value;
    }

    /// <summary>How many times the app lookup hook ran.</summary>
    public int LookupCount => Lookup.LookupCount;

    /// <summary>The framework\'s by-address read, as the workflow performed it.</summary>
    public UserLookupStub<TestIdentityUser> Lookup { get; } = UserLookupStub.Wire<TestIdentityUser>(unitOfWork);
}
