using System.Globalization;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.ValueObjects.Contact;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.Administration.TwoFactorRemoval;

/// <summary>
/// Staff remove a second factor its owner lost, in
/// <see cref="TwoFactorRemovalServiceBase{TUser}"/>: the refusals and their order, the one transaction
/// that records the removal, removes the factor and signs the person out or does none of it, the email
/// in the person's language that cannot undo a removal, and log lines without the check or the address.
/// </summary>
public sealed class TwoFactorRemovalServiceBaseTests : IDisposable
{
    private const UserIdentifierType TargetId = 4207;
    private const UserIdentifierType ActorId = 7151;
    private const string Admin = "Admin";
    private const string Support = "Support";
    private const string Member = "Member";
    private const string Address = "lost.phone@example.com";
    private const string Check = "Passport shown on a video call";

    private const string Trail = "trail";
    private const string Factor = "factor";
    private const string Sessions = "sessions";

    private static readonly DateTimeOffset Now = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    private readonly Mock<IRepository<RemovalTestUser, UserIdentifierType>> _repository = new();
    private readonly Mock<ITwoFactorStore> _twoFactor = new();
    private readonly Mock<IRefreshSessionStore> _sessionStore = new();
    private readonly Mock<IAuditTrailWriter> _auditTrail = new();
    private readonly Mock<IEmailSender> _emailSender = new();
    private readonly LineLogger _logger = new();
    private readonly LedgerUnitOfWork _unitOfWork;
    private readonly List<SentEmail> _sent = [];
    private readonly RemovalTestUser _target;
    private readonly RefreshSession[] _targetSessions = [Session("phone"), Session("laptop")];

    public TwoFactorRemovalServiceBaseTests()
    {
        _unitOfWork = new LedgerUnitOfWork(_repository.Object);
        _target = new RemovalTestUser { Id = TargetId, Email = Email.Create(Address).Value! };
        _target.SeedPreferences("en", theme: null);
        ArrangeAccount(_target);
        ArrangeFactor(on: true);

        _auditTrail
            .Setup(a => a.RecordWithNoteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UserIdentifierType?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => _unitOfWork.Record(Trail))
            .ReturnsAsync(true);
        _twoFactor
            .Setup(t => t.DisableAsync(TargetId, It.IsAny<CancellationToken>()))
            .Callback(() => _unitOfWork.Record(Factor))
            .ReturnsAsync(Result.Success());
        _sessionStore
            .Setup(s => s.GetUnrevokedByUserAsync(TargetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_targetSessions);
        _sessionStore
            .Setup(s => s.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _unitOfWork.Record(Sessions))
            .ReturnsAsync(2);
        _emailSender
            .Setup(e => e.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((string to, string subject, string body, bool isHtml, CancellationToken _) =>
                _sent.Add(new SentEmail(to, subject, body, isHtml, _unitOfWork.InTransaction, [.. _unitOfWork.Lasting])))
            .Returns(Task.CompletedTask);
    }

    public static TheoryData<string?> InvalidChecks =>
        [new TheoryDataRow<string?>(null), string.Empty, "          ", "123456789", "   123456789   ", new string('c', 501)];

    public static TheoryData<string> ValidChecks =>
        ["1234567890", "   1234567890   ", new string('c', 500), " " + new string('c', 500) + " "];

    public void Dispose() => _unitOfWork.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheConstants_AreTheAgreedOnes()
    {
        TwoFactorRemovalServiceBase<RemovalTestUser>.IdentityCheckMinLength.Should().Be(10);
        TwoFactorRemovalServiceBase<RemovalTestUser>.IdentityCheckMaxLength.Should().Be(500);
        TwoFactorRemovalServiceBase<RemovalTestUser>.IdentityCheckInvalidCode.Should().Be("UserAdministration.IdentityCheckInvalid");
        TwoFactorRemovalServiceBase<RemovalTestUser>.RemovalNotRecordedCode.Should().Be("UserAdministration.RemovalNotRecorded");
        TwoFactorRemovalServiceBase<RemovalTestUser>.AuditOperation.Should().Be("TwoFactorRemoved");
    }

    // ---- The refusals: each case also holds every later reason to refuse, so the order shows ----
    [Fact]
    public async Task OnesOwnAccount_IsRefusedFirst()
    {
        ArrangeAccount(null);
        ArrangeFactor(on: false);

        var result = await RemoveAsync(Actor(TargetId, Support), check: "short");

        AssertRefused(result, "UserAdministration.Self", ErrorType.Forbidden, actorId: TargetId);
    }

    [Theory]
    [MemberData(nameof(InvalidChecks))]
    public async Task AnIdentityCheckOutsideTenToFiveHundredCharacters_IsRefused_BeforeTheMissingAccount(string? check)
    {
        ArrangeAccount(null);
        ArrangeFactor(on: false);

        var result = await RemoveAsync(Actor(ActorId, Support), check);

        AssertRefused(result, "UserAdministration.IdentityCheckInvalid", ErrorType.Validation);
    }

    [Theory]
    [MemberData(nameof(ValidChecks))]
    public async Task AnIdentityCheckOfTenToFiveHundredCharacters_IsTaken_AndRecordedTrimmed(string check)
    {
        var result = await RemoveAsync(Actor(ActorId, Admin), check);

        result.IsSuccess.Should().BeTrue();
        VerifyRecorded(check.Trim());
    }

    [Fact]
    public async Task AMissingAccount_IsNotFound_BeforeTheSecondFactorIsLookedAt()
    {
        ArrangeAccount(null);
        ArrangeFactor(on: false);

        var result = await RemoveAsync(Actor(ActorId, Support));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Type.Should().Be(ErrorType.NotFound);
        AssertNothingDone();
    }

    [Fact]
    public async Task AnAccountWhoseRoleIsAboveTheActors_IsRefused_BeforeTheSecondFactorIsLookedAt()
    {
        _target.Role = Admin;
        ArrangeFactor(on: false);

        var result = await RemoveAsync(Actor(ActorId, Support));

        AssertRefused(result, "UserAdministration.PrivilegeCeiling", ErrorType.Forbidden);
    }

    [Fact]
    public async Task AnActorWhoHoldsEveryPermissionOfTheRole_IsLetThrough()
    {
        _target.Role = Admin;

        (await RemoveAsync(Actor(ActorId, Admin))).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAccountWithoutASecondFactor_IsAConflict(bool hasState)
    {
        ArrangeFactor(hasState ? false : null);

        var result = await RemoveAsync(Actor(ActorId, Admin));

        AssertRefused(result, "Authentication.TwoFactorNotEnrolled", ErrorType.Conflict);
    }

    // ---- The one transaction ----
    [Fact]
    public async Task ARemoval_IsRecordedThenRemovedThenSignedOut_InOneTransaction()
    {
        var result = await RemoveAsync(Actor(ActorId, Admin));

        result.IsSuccess.Should().BeTrue();
        _unitOfWork.Transactions.Should().Be(1);
        _unitOfWork.Lasting.Should().Equal(Trail, Factor, Sessions);
        _twoFactor.Verify(t => t.DisableAsync(TargetId, It.IsAny<CancellationToken>()), Times.Once);
        _targetSessions.Should().OnlyContain(session => session.IsRevoked && session.RevokedAt == Now.UtcDateTime);
    }

    [Fact]
    public async Task TheTrail_NamesTheAccountTheOperationTheActorAndTheCheck()
    {
        await RemoveAsync(Actor(ActorId, Admin), check: $"  {Check}  ");

        VerifyRecorded(Check);
    }

    [Fact]
    public async Task ATrailThatRecordsNothing_FailsTheRemoval_AndNothingIsRemoved()
    {
        _auditTrail
            .Setup(a => a.RecordWithNoteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UserIdentifierType?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await RemoveAsync(Actor(ActorId, Admin));

        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("UserAdministration.RemovalNotRecorded");
        error.Type.Should().Be(ErrorType.Unexpected);
        _unitOfWork.Lasting.Should().BeEmpty();
        _sent.Should().BeEmpty();
        AssertLogsAreClean();
    }

    [Fact]
    public async Task ARefusalOfTheStore_IsTheAnswer_AndTheRecordIsUndone()
    {
        var refusal = Error.Conflict("App.AccountFrozen", "The account is frozen.", "User");
        _twoFactor.Setup(t => t.DisableAsync(TargetId, It.IsAny<CancellationToken>())).ReturnsAsync(Result.Failure(refusal));

        var result = await RemoveAsync(Actor(ActorId, Admin));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("App.AccountFrozen");
        _unitOfWork.Lasting.Should().BeEmpty("a removal that did not happen must not stay on the trail");
        _sent.Should().BeEmpty();
    }

    // Whether the exception comes out or becomes a failed result is not agreed; that it is no success is.
    [Theory]
    [InlineData("record")]
    [InlineData("remove")]
    [InlineData("read sessions")]
    [InlineData("save sessions")]
    [InlineData("commit")]
    public async Task AnExceptionInAnyStep_IsNoSuccess_UndoesAllOfIt_AndSendsNoEmail(string step)
    {
        ArrangeException(step, new InvalidOperationException("the database went away"));

        bool succeeded;
        try
        {
            succeeded = (await RemoveAsync(Actor(ActorId, Admin))).IsSuccess;
        }
        catch (InvalidOperationException)
        {
            succeeded = false;
        }

        succeeded.Should().BeFalse();
        _unitOfWork.Transactions.Should().Be(1);
        _unitOfWork.Lasting.Should().BeEmpty();
        _sent.Should().BeEmpty();
        AssertLogsAreClean();
    }

    // ---- The email ----
    [Fact]
    public async Task ThePerson_IsToldByAnHtmlEmail_AfterTheRemovalIsSaved()
    {
        var result = await RemoveAsync(Actor(ActorId, Admin));

        result.Value.Should().Be(new TwoFactorRemovalResponse(PersonNotified: true));
        var email = _sent.Should().ContainSingle().Subject;
        email.To.Should().Be(Address);
        email.IsHtml.Should().BeTrue();
        email.Subject.Should().NotBeNullOrWhiteSpace();
        email.Body.Should().MatchRegex("<[a-z][^>]*>", "it is sent as HTML");
        email.InTransaction.Should().BeFalse("a rolled back removal must not have been announced");
        email.LastingBefore.Should().Equal(Trail, Factor, Sessions);
    }

    [Fact]
    public async Task ATransactionThatIsRunAgain_StillSendsOneEmail()
    {
        _unitOfWork.RetriesOnce = true;

        (await RemoveAsync(Actor(ActorId, Admin))).IsSuccess.Should().BeTrue();

        _unitOfWork.Lasting.Should().StartWith([Trail, Factor]);
        _sent.Should().ContainSingle();
    }

    [Fact]
    public async Task TheEmail_IsInThePersonsLanguage_NotTheStaffMembers()
    {
        var english = await EmailForAsync(personLanguage: "en", staffLanguage: "es");
        var spanish = await EmailForAsync(personLanguage: "es", staffLanguage: "en");
        var englishToo = await EmailForAsync(personLanguage: "en", staffLanguage: "en");

        english.Subject.Should().Be(englishToo.Subject);
        english.Body.Should().Be(englishToo.Body);
        spanish.Subject.Should().NotBe(english.Subject);
        spanish.Body.Should().NotBe(english.Body);
    }

    [Theory]
    [InlineData("en", "es")]
    [InlineData("es", "en")]
    public async Task AnAppsOwnEmail_IsComposedInThePersonsLanguage(string personLanguage, string staffLanguage)
    {
        _target.SeedPreferences(personLanguage, theme: null);
        var sut = new OwnEmailTwoFactorRemovalService(
            _unitOfWork, _twoFactor.Object, SessionsService(), _auditTrail.Object, Rules(), _emailSender.Object, _logger);

        await UnderUiCultureAsync(staffLanguage, () => sut.RemoveAsync(Actor(ActorId, Admin), TargetId, Check, Ct));

        var email = _sent.Should().ContainSingle().Subject;
        email.Subject.Should().Be("subject-" + personLanguage);
        email.Body.Should().Be($"<p>body-{personLanguage}</p>");
    }

    // The server's own words often repeat the address, so the exception is part of what a line may not hold.
    [Fact]
    public async Task AFailedSend_KeepsTheRemoval_SaysSo_AndLogsOneWarning()
    {
        _emailSender
            .Setup(e => e.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException($"550 5.1.1 <{Address}>: Recipient address rejected"));

        var result = await RemoveAsync(Actor(ActorId, Admin));

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(new TwoFactorRemovalResponse(PersonNotified: false));
        _unitOfWork.Lasting.Should().Equal(Trail, Factor, Sessions);
        _logger.Lines.Should().ContainSingle(line => line.Level == LogLevel.Warning);
        AssertLogsAreClean();
    }

    // ---- The log ----
    [Fact]
    public async Task ARemoval_IsLogged_NamingTheAccountAndTheActorById()
    {
        await RemoveAsync(Actor(ActorId, Admin));

        _logger.Lines.Should().NotBeEmpty();
        _logger.Lines.Should().NotContain(line => line.Level >= LogLevel.Warning);
        AssertLogsAreClean();
    }

    // -- Helpers --
    private static RefreshSession Session(string token) =>
        RefreshSession.Create(TargetId, token, Now.UtcDateTime.AddHours(-1), Now.UtcDateTime.AddDays(30)).Value!;

    private static ClaimsPrincipal Actor(UserIdentifierType id, string role) =>
        new(new ClaimsIdentity(
            [new Claim(AuthClaimTypes.Subject, id.ToString(CultureInfo.InvariantCulture)), new Claim(ClaimTypes.Role, role)],
            "Bearer"));

    // Admin holds both administration permissions, Support only manages users, Member holds nothing.
    private static UserAdministrationRules Rules() =>
        new(new PermissionRegistry(new Dictionary<string, IReadOnlySet<string>>
        {
            [Admin] = new HashSet<string>(StringComparer.Ordinal) { AdministrationPermissions.ManageUsers, AdministrationPermissions.ManageRoles },
            [Support] = new HashSet<string>(StringComparer.Ordinal) { AdministrationPermissions.ManageUsers },
            [Member] = new HashSet<string>(StringComparer.Ordinal),
        }));

    private static async Task UnderUiCultureAsync(string culture, Func<Task> action)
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

    // The real one, so the sign-out is the framework's own over the store double.
    private UserSessionsAdministrationService SessionsService() => new(_sessionStore.Object, new FakeTimeProvider(Now));

    private Task<Result<TwoFactorRemovalResponse>> RemoveAsync(ClaimsPrincipal actor, string? check = Check) =>
        new TestTwoFactorRemovalService(
            _unitOfWork, _twoFactor.Object, SessionsService(), _auditTrail.Object, Rules(), _emailSender.Object, _logger)
            .RemoveAsync(actor, TargetId, check, Ct);

    private async Task<SentEmail> EmailForAsync(string personLanguage, string staffLanguage)
    {
        _sent.Clear();
        _target.SeedPreferences(personLanguage, theme: null);

        await UnderUiCultureAsync(staffLanguage, () => RemoveAsync(Actor(ActorId, Admin)));

        return _sent.Should().ContainSingle().Subject;
    }

    private void ArrangeAccount(RemovalTestUser? user)
    {
        _repository.Setup(r => r.GetByIdAsync(TargetId, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        _repository
            .Setup(r => r.GetByIdAsync(TargetId, It.IsAny<IEnumerable<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
    }

    /// <summary>The account's two-factor state: on, off, or none at all for null.</summary>
    private void ArrangeFactor(bool? on) =>
        _twoFactor
            .Setup(t => t.GetAsync(TargetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(on is { } enabled ? Mock.Of<ITwoFactorUserState>(state => state.IsTwoFactorEnabled == enabled) : null);

    private void ArrangeException(string step, Exception exception)
    {
        switch (step)
        {
            case "record":
                _auditTrail
                    .Setup(a => a.RecordWithNoteAsync(
                        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UserIdentifierType?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(exception);
                break;
            case "remove":
                _twoFactor.Setup(t => t.DisableAsync(TargetId, It.IsAny<CancellationToken>())).ThrowsAsync(exception);
                break;
            case "read sessions":
                _sessionStore.Setup(s => s.GetUnrevokedByUserAsync(TargetId, It.IsAny<CancellationToken>())).ThrowsAsync(exception);
                break;
            case "save sessions":
                _sessionStore.Setup(s => s.SaveChangesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(exception);
                break;
            case "commit":
                _unitOfWork.CommitFailure = exception;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(step), step, null);
        }
    }

    private void VerifyRecorded(string check) =>
        _auditTrail.Verify(
            a => a.RecordWithNoteAsync(
                typeof(RemovalTestUser).FullName!, "4207", "TwoFactorRemoved", ActorId, "IdentityCheck", check, It.IsAny<CancellationToken>()),
            Times.Once);

    private void AssertRefused(Result result, string code, ErrorType type, UserIdentifierType actorId = ActorId)
    {
        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be(code);
        error.Type.Should().Be(type);
        AssertNothingDone(actorId);
    }

    private void AssertNothingDone(UserIdentifierType actorId = ActorId)
    {
        _unitOfWork.Lasting.Should().BeEmpty();
        _auditTrail.Invocations.Should().BeEmpty();
        _twoFactor.Verify(t => t.DisableAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()), Times.Never);
        _sessionStore.Invocations.Should().BeEmpty();
        _targetSessions.Should().OnlyContain(session => !session.IsRevoked);
        _sent.Should().BeEmpty();
        AssertLogsAreClean(actorId);
    }

    /// <summary>Every line names both accounts by id, and none holds the identity check or the address.</summary>
    private void AssertLogsAreClean(UserIdentifierType actorId = ActorId)
    {
        foreach (var line in _logger.Lines)
        {
            line.Values.Should().Contain(TargetId).And.Contain(actorId);
            line.Everything.Should().NotContain(Check).And.NotContain(Address);
        }
    }

    private sealed record SentEmail(
        string To, string Subject, string Body, bool IsHtml, bool InTransaction, IReadOnlyList<string> LastingBefore);
}
