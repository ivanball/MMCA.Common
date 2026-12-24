using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.SoftDeletedUsers;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Permissions;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Administration;

/// <summary>
/// One stored account behind the framework's real administration service, so the controller tests see
/// the answer a caller gets rather than what the controller asks a mock.
/// </summary>
internal sealed class AdministeredAccounts
{
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IRepository<AdministeredAccount, UserIdentifierType>> _repository = new();
    private readonly Mock<IRefreshSessionStore> _sessions = new();
    private readonly UserIdentifierType _id;

    public AdministeredAccounts(UserIdentifierType id)
    {
        _id = id;
        _unitOfWork.Setup(u => u.GetRepository<AdministeredAccount, UserIdentifierType>()).Returns(_repository.Object);
        _sessions
            .Setup(s => s.GetUnrevokedByUserAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Holds("Member");
    }

    /// <summary>Gets what was done to the account: "lock", "unlock" or the role applied.</summary>
    public List<string> Applied { get; } = [];

    /// <summary>Makes the stored account hold <paramref name="role"/>.</summary>
    public void Holds(string role) =>
        _repository
            .Setup(r => r.GetByIdAsync(_id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdministeredAccount { Id = _id, Role = role });

    /// <summary>Removes the stored account.</summary>
    public void Vanishes() =>
        _repository
            .Setup(r => r.GetByIdAsync(_id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((AdministeredAccount?)null);

    public void VerifyNothingLoaded() =>
        _repository.Verify(r => r.GetByIdAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()), Times.Never);

    /// <summary>The service as a host with these registrations composes it.</summary>
    public IUserAdministrationService<TestUserDto> Service(
        IPermissionRegistry? registry = null,
        ITwoFactorStore? twoFactorStore = null,
        params string[] secondFactorRoles)
    {
        var settings = new MultiFactorAuthorizationSettings();
        foreach (var role in secondFactorRoles)
        {
            settings.RequiredForRoles.Add(role);
        }

        return new AccountAdministration(
            _unitOfWork.Object,
            _sessions.Object,
            new UserAdministrationRules(registry, twoFactorStore, Options.Create(settings)),
            Applied);
    }

    private sealed class AccountAdministration(
        IUnitOfWork unitOfWork,
        IRefreshSessionStore sessions,
        UserAdministrationRules rules,
        List<string> applied)
        : UserAdministrationServiceBase<AdministeredAccount, TestUserDto>(
            unitOfWork, sessions, TimeProvider.System, Mock.Of<ISoftDeletedUserMarkerWriter>(), rules, NullLogger.Instance)
    {
        protected override TestUserDto MapToDto(AdministeredAccount user) => new(user.Id, "user@example.com");

        protected override bool IsLocked(AdministeredAccount user) => false;

        protected override Result ApplyLockState(AdministeredAccount user, bool locked, DateTime utcNow)
        {
            applied.Add(locked ? "lock" : "unlock");
            return Result.Success();
        }

        protected override string GetRole(AdministeredAccount user) => user.Role;

        protected override Result ApplyRole(AdministeredAccount user, string role)
        {
            applied.Add(role);
            user.Role = role;
            return Result.Success();
        }

        protected override Result ValidateRequestedRole(string role) =>
            string.Equals(role, "Nonexistent", StringComparison.Ordinal)
                ? Result.Failure(Error.Validation("User.Role.Invalid", "The role is not valid.", "roles"))
                : Result.Success();

        protected override Error CreateExactlyOneRoleError() =>
            Error.Validation("App.ExactlyOneRole", "Exactly one role is required.", "SetRolesAsync", "Roles");
    }
}

/// <summary>The stored account. Public because Moq proxies <c>IRepository</c> closed over it.</summary>
public sealed class AdministeredAccount : AuditableAggregateRootEntity<UserIdentifierType>
{
    public string Role { get; set; } = string.Empty;
}
