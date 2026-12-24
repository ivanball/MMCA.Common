using System.Globalization;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.SoftDeletedUsers;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.Administration;

/// <summary>
/// The administration rules hold at the service, so a caller that is not an HTTP request (a job, a
/// message handler, an MCP tool) meets them too: no administrator acts on their own account, none
/// grants or administers more than they hold, and a role that needs a second factor goes only to an
/// enrolled account. A refusal changes and saves nothing.
/// </summary>
public sealed class UserAdministrationRulesTests
{
    private const UserIdentifierType TargetId = 7;
    private const UserIdentifierType ActorId = 71;
    private const string Admin = "Admin";
    private const string Support = "Support";
    private const string Member = "Member";

    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IRepository<AdminTestUser, UserIdentifierType>> _repository = new();
    private readonly Mock<ITwoFactorStore> _twoFactor = new();
    private readonly AdminTestUser _target = new() { Id = TargetId, Role = Member };

    public UserAdministrationRulesTests()
    {
        _unitOfWork.Setup(u => u.GetRepository<AdminTestUser, UserIdentifierType>()).Returns(_repository.Object);
        _repository.Setup(r => r.GetByIdAsync(TargetId, It.IsAny<CancellationToken>())).ReturnsAsync(_target);
    }

    public static TheoryData<string> Actions => new() { "lock", "unlock", "roles" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task OnesOwnAccount_IsRefusedBeforeAnythingIsLoaded(string action)
    {
        var result = await ActAsync(action, Actor(TargetId, Admin), Admin);

        AssertRefused(result, "UserAdministration.Self", ErrorType.Forbidden);
        _repository.Verify(r => r.GetByIdAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task AnAccountWhoseRoleGrantsMoreThanTheActorHolds_IsRefused(string action)
    {
        _target.Role = Admin;

        var result = await ActAsync(action, Actor(ActorId, Support), Member);

        AssertRefused(result, "UserAdministration.PrivilegeCeiling", ErrorType.Forbidden);
        _target.Role.Should().Be(Admin);
    }

    [Fact]
    public async Task ARoleThatGrantsMoreThanTheActorHolds_IsRefused()
    {
        var result = await ActAsync("roles", Actor(ActorId, Support), Admin);

        AssertRefused(result, "UserAdministration.PrivilegeCeiling", ErrorType.Forbidden);
        _target.Role.Should().Be(Member);
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task AnActorWhoHoldsEveryPermissionOfBothRoles_IsLetThrough(string action)
    {
        _target.Role = Support;
        ArrangeSecondFactor(Enrolled(true));

        (await ActAsync(action, Actor(ActorId, Admin), Admin)).IsSuccess.Should().BeTrue();

        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task APermissionClaim_CountsAsHoldingIt()
    {
        ArrangeSecondFactor(Enrolled(true));
        var actor = Actor(ActorId, Support, new Claim(AuthClaimTypes.Permission, AdministrationPermissions.ManageRoles));

        (await ActAsync("roles", actor, Admin)).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task WithNoPermissionRegistry_ThereIsNoCeiling(string action)
    {
        var sut = CreateSut(new UserAdministrationRules());

        (await ActAsync(sut, action, Actor(ActorId, Member), Admin)).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARoleThatNeedsASecondFactor_IsRefusedForAnAccountWithoutOne(bool hasState)
    {
        ArrangeSecondFactor(hasState ? Enrolled(false) : null);

        var result = await ActAsync("roles", Actor(ActorId, Admin), Admin);

        AssertRefused(result, "UserAdministration.SecondFactorNotEnrolled", ErrorType.Conflict);
        _target.Role.Should().Be(Member);
    }

    [Fact]
    public async Task ARoleThatNeedsASecondFactor_GoesToAnEnrolledAccount()
    {
        ArrangeSecondFactor(Enrolled(true));

        (await ActAsync("roles", Actor(ActorId, Admin), Admin)).IsSuccess.Should().BeTrue();

        _target.Role.Should().Be(Admin);
    }

    [Fact]
    public async Task ARoleThatNeedsNoSecondFactor_IsGivenWithoutReadingTheAccountsState()
    {
        (await ActAsync("roles", Actor(ActorId, Admin), Support)).IsSuccess.Should().BeTrue();

        _twoFactor.Verify(t => t.GetAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ClaimsPrincipal Actor(UserIdentifierType id, string role, params Claim[] extra) =>
        new(new ClaimsIdentity(
            [
                new Claim(AuthClaimTypes.Subject, id.ToString(CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Role, role),
                .. extra,
            ],
            "Bearer"));

    private static Task<Result> ActAsync(TestUserAdministrationService sut, string action, ClaimsPrincipal actor, string role) =>
        action switch
        {
            "lock" => sut.SetLockedAsync(actor, TargetId, locked: true, Ct),
            "unlock" => sut.SetLockedAsync(actor, TargetId, locked: false, Ct),
            _ => sut.SetRolesAsync(actor, TargetId, [role], Ct),
        };

    // Admin holds both administration permissions, Support only manages users, Member holds nothing;
    // Admin needs a second factor.
    private Task<Result> ActAsync(string action, ClaimsPrincipal actor, string role)
    {
        var settings = new MultiFactorAuthorizationSettings();
        settings.RequiredForRoles.Add(Admin);
        var registry = new PermissionRegistry(new Dictionary<string, IReadOnlySet<string>>
        {
            [Admin] = new HashSet<string>(StringComparer.Ordinal) { AdministrationPermissions.ManageUsers, AdministrationPermissions.ManageRoles },
            [Support] = new HashSet<string>(StringComparer.Ordinal) { AdministrationPermissions.ManageUsers },
            [Member] = new HashSet<string>(StringComparer.Ordinal),
        });

        return ActAsync(CreateSut(new UserAdministrationRules(registry, _twoFactor.Object, Options.Create(settings))), action, actor, role);
    }

    private TestUserAdministrationService CreateSut(UserAdministrationRules rules) =>
        new(
            _unitOfWork.Object,
            new InMemoryRefreshSessionStore(),
            TimeProvider.System,
            Mock.Of<ISoftDeletedUserMarkerWriter>(),
            rules,
            NullLogger.Instance);

    private static ITwoFactorUserState Enrolled(bool on) => Mock.Of<ITwoFactorUserState>(s => s.IsTwoFactorEnabled == on);

    private void ArrangeSecondFactor(ITwoFactorUserState? state) =>
        _twoFactor.Setup(t => t.GetAsync(TargetId, It.IsAny<CancellationToken>())).ReturnsAsync(state);

    private void AssertRefused(Result result, string code, ErrorType type)
    {
        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be(code);
        error.Type.Should().Be(type);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
}
