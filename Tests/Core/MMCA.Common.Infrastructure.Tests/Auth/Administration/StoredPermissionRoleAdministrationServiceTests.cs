using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.Permissions;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Auth.Administration;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Shared.Auth.Responses;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Auth.Administration;

/// <summary>
/// The shipped role-administration service: the role universe it reports, the two lists it keeps
/// disjoint, the diff a set performs, and the two refusals that keep stored data from either
/// inventing a capability or taking over the screen that edits it.
/// </summary>
/// <remarks>
/// Everything here runs on in-memory doubles. The store's real EF implementation is exercised
/// elsewhere; what is under test is the policy this service adds on top of it, and that policy must
/// be assertable without a database.
/// </remarks>
public sealed class StoredPermissionRoleAdministrationServiceTests
{
    private const string Manage = "sessions:manage";
    private const string Read = "sessions:read";
    private const string Export = "reports:export";
    private const UserIdentifierType OperatorId = 7151;

    private readonly FakeGrantStore _store = new();
    private readonly FakeGrantCache _cache = new();
    private readonly Mock<IPermissionGrantCacheInvalidator> _invalidator = new();
    private readonly Mock<IDbContextFactory> _dbContextFactory = new();
    private readonly Mock<IDistributedLock> _lock = new();
    private readonly Mock<IAuditTrailWriter> _trail = new();
    private int _transactions;

    public StoredPermissionRoleAdministrationServiceTests()
    {
        _invalidator
            .Setup(x => x.InvalidateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // The unit runs the operation once, as the real factory does on a first attempt.
        _dbContextFactory
            .Setup(f => f.ExecuteInTransactionAsync(
                It.IsAny<Func<CancellationToken, Task<Result<RolePermissionsResponse>>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<Result<RolePermissionsResponse>>> operation, CancellationToken ct) =>
            {
                _transactions++;
                return operation(ct);
            });

        _lock
            .Setup(l => l.TryAcquireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IAsyncDisposable>());
    }

    // ── The role universe ──
    [Fact]
    public async Task ListRolesAsync_UnionsTheCatalog_TheConfiguredRoles_AndTheRolesWithGrants()
    {
        await _store.GrantAsync("Auditor", Read);
        var sut = CreateService(
            compiled: new PermissionRegistryBuilder().Grant("Manager", Manage),
            knownRoles: ["Member"]);

        var result = await sut.ListRolesAsync();

        result.IsSuccess.Should().BeTrue();
        result.Value!.Select(role => role.Role).Should().Equal("Auditor", "Manager", "Member");
    }

    [Fact]
    public async Task ListRolesAsync_ReportsTheCompiledAndStoredListsApartAndDisjoint()
    {
        await _store.GrantAsync("Manager", Export);
        _cache.Set("Manager", Export);
        var sut = CreateService(
            compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Export));

        var result = await sut.ListRolesAsync();

        var manager = result.Value!.Single();
        // The stored half is subtracted, so the read-only list really is only what the code grants.
        manager.RegisteredPermissions.Should().Equal(Manage);
        manager.StoredPermissions.Should().Equal(Export);
    }

    [Fact]
    public async Task GetCatalogAsync_ReportsTheSameRoleUniverseAndTheCompiledPermissionsOnly()
    {
        await _store.GrantAsync("Auditor", "legacy:permission");
        var sut = CreateService(
            compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Read),
            knownRoles: ["Member"]);

        var result = await sut.GetCatalogAsync();

        result.IsSuccess.Should().BeTrue();
        result.Value!.Roles.Should().Equal("Auditor", "Manager", "Member");
        // The catalog is the compiled universe: widening it with whatever happens to be stored
        // (here, "legacy:permission") would let one typo legitimize itself.
        result.Value.Permissions.Should().Equal(Manage, Read);
    }

    // ── Reading one role ──
    [Fact]
    public async Task GetRoleAsync_ForARoleNobodyDeclaredOrGranted_IsNotFound()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage));

        var result = await sut.GetRoleAsync("Ghost");

        result.IsFailure.Should().BeTrue();
        result.Errors[0].Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task GetRoleAsync_ForACatalogRoleWithNoStoredGrant_ReportsItsCompiledPermissions()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage));

        var result = await sut.GetRoleAsync("Manager");

        result.IsSuccess.Should().BeTrue();
        result.Value!.RegisteredPermissions.Should().Equal(Manage);
        result.Value.StoredPermissions.Should().BeEmpty();
    }

    // ── Setting the stored half ──
    [Fact]
    public async Task SetStoredPermissionsAsync_AddsWhatIsNewAndRemovesWhatIsGone()
    {
        await _store.GrantAsync("Manager", Read);
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Read, Export));

        var result = await sut.SetStoredPermissionsAsync("Manager", [Export], changedBy: "operator");

        result.IsSuccess.Should().BeTrue();
        result.Value!.StoredPermissions.Should().Equal(Export);
        (await _store.GetPermissionsAsync("Manager")).Should().Equal(Export);
        _store.GrantedBy.Should().Contain("operator", "the caller is recorded on the rows a set creates");
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_InvalidatesTheSnapshotOnceSoTheEditIsLiveNextRequest()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage));

        await sut.SetStoredPermissionsAsync("Manager", [Manage]);

        _invalidator.Verify(x => x.InvalidateAsync("Manager", It.IsAny<CancellationToken>()), Times.Once);
    }

    // M230: the store's role predicate is only as case-insensitive as the column's collation, so the
    // service must hand it one canonical spelling (the catalog's) whatever casing the route carried.
    [Fact]
    public async Task SetStoredPermissionsAsync_WithADifferentlyCasedRole_WritesUnderTheCatalogSpelling()
    {
        var store = new Mock<IPermissionGrantStore>();
        store.Setup(s => s.GetPermissionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string role, CancellationToken _) => role == "Manager" ? [Read] : []);
        store.Setup(s => s.GrantAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        store.Setup(s => s.RevokeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        var sut = CreateService(
            compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Read, Export),
            store: store.Object);

        var result = await sut.SetStoredPermissionsAsync("manager", [Export]);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Role.Should().Be("Manager");
        store.Verify(s => s.GrantAsync("Manager", Export, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        store.Verify(
            s => s.RevokeAsync("Manager", Read, It.IsAny<CancellationToken>()),
            Times.Once,
            "the permission the operator removed must be revoked from the stored spelling's row");
        store.Verify(
            s => s.GrantAsync("manager", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // L59: a set that stops part-way after its writes began is rolled back by its unit, and the
    // snapshot is invalidated on every such exit, not only on success, so this process never keeps a
    // snapshot the database no longer matches.
    [Fact]
    public async Task SetStoredPermissionsAsync_WhenTheStoreThrowsPartWay_StillInvalidatesTheSnapshot()
    {
        var store = new Mock<IPermissionGrantStore>();
        store.Setup(s => s.GetPermissionsAsync("Manager", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        store.SetupSequence(s => s.GrantAsync("Manager", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success())
            .ThrowsAsync(new InvalidOperationException("connection lost"));
        var sut = CreateService(
            compiled: new PermissionRegistryBuilder().Grant("Manager", Read, Export),
            store: store.Object);

        var act = () => sut.SetStoredPermissionsAsync("Manager", [Read, Export]);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _invalidator.Verify(x => x.InvalidateAsync("Manager", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_WhenAGrantFailsPartWay_StillInvalidatesTheSnapshot()
    {
        var store = new Mock<IPermissionGrantStore>();
        store.Setup(s => s.GetPermissionsAsync("Manager", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        store.SetupSequence(s => s.GrantAsync("Manager", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success())
            .ReturnsAsync(Result.Failure(Error.Validation("PermissionGrant.RoleInvalid", "rejected", "test")));
        var sut = CreateService(
            compiled: new PermissionRegistryBuilder().Grant("Manager", Read, Export),
            store: store.Object);

        var result = await sut.SetStoredPermissionsAsync("Manager", [Read, Export]);

        result.IsFailure.Should().BeTrue();
        _invalidator.Verify(x => x.InvalidateAsync("Manager", It.IsAny<CancellationToken>()), Times.Once);
    }
    [Fact]
    public async Task SetStoredPermissionsAsync_WithAnEmptySet_RemovesEveryStoredGrant()
    {
        await _store.GrantAsync("Manager", Read);
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Read));

        var result = await sut.SetStoredPermissionsAsync("Manager", []);

        result.IsSuccess.Should().BeTrue();
        (await _store.GetPermissionsAsync("Manager")).Should().BeEmpty();
    }

    // A blank name is a malformed set, never a shorter one: read as an empty set it would remove every
    // grant the role has.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task SetStoredPermissionsAsync_WithOnlyABlankPermission_IsRefusedAndTheRoleKeepsItsGrants(string? blank)
    {
        await _store.GrantAsync("Manager", Read);
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Admin", Manage, Read, Export), knownRoles: ["Manager"]);

        var result = await sut.SetStoredPermissionsAsync("Manager", [blank!]);

        (await _store.GetPermissionsAsync("Manager")).Should().Equal([Read], "a refused set removes nothing");
        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "SetRolePermissions.PermissionName.Required" && e.Type == ErrorType.Validation);
        _invalidator.Verify(x => x.InvalidateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_WithABlankAmongValidPermissions_IsRefusedAndWritesNothing()
    {
        await _store.GrantAsync("Manager", Read);
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Admin", Manage, Read, Export), knownRoles: ["Manager"]);

        var result = await sut.SetStoredPermissionsAsync("Manager", [Export, " "]);

        (await _store.GetPermissionsAsync("Manager")).Should().Equal([Read], "the valid names are not applied without the malformed one");
        result.Errors.Should().ContainSingle(e =>
            e.Code == "SetRolePermissions.PermissionName.Required" && e.Type == ErrorType.Validation);
        _invalidator.Verify(x => x.InvalidateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // -- Control: surrounding spaces are not a blank name --
    [Fact]
    public async Task SetStoredPermissionsAsync_WithSpacesAroundAPermission_StoresTheTrimmedName()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Admin", Manage, Read, Export), knownRoles: ["Manager"]);

        var result = await sut.SetStoredPermissionsAsync("Manager", [$" {Export} "]);

        result.IsSuccess.Should().BeTrue();
        (await _store.GetPermissionsAsync("Manager")).Should().Equal(Export);
    }

    // ── The two refusals ──
    [Fact]
    public async Task SetStoredPermissionsAsync_RefusesToStoreManageRoles()
    {
        // Compiled in, so it is a legitimate catalog entry: the refusal is about what a stored ROW
        // may say, not about whether the permission exists.
        var sut = CreateService(
            compiled: new PermissionRegistryBuilder().Grant("Manager", AdministrationPermissions.ManageRoles));

        var result = await sut.SetStoredPermissionsAsync("Manager", [AdministrationPermissions.ManageRoles]);

        result.IsFailure.Should().BeTrue();
        result.Errors[0].Code.Should().Be("PermissionGrant.ManageRolesMustBeCompiled");
        result.Errors[0].Type.Should().Be(ErrorType.Validation);
        _store.Grants.Should().BeEmpty("a refused set writes nothing at all");
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_RefusesAPermissionTheCatalogDoesNotContain()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage));

        var result = await sut.SetStoredPermissionsAsync("Manager", [Manage, "sessions:manaeg"]);

        result.IsFailure.Should().BeTrue();
        result.Errors[0].Code.Should().Be("PermissionGrant.UnknownPermission");
        result.Errors[0].Message.Should().Contain("sessions:manaeg");
        _store.Grants.Should().BeEmpty("a typo must not become a row no endpoint ever checks");
    }

    // -- API-103: the privilege ceiling on what a set ADDS --
    [Fact]
    public async Task SetStoredPermissionsAsync_AddingAPermissionTheCallerDoesNotHold_IsForbiddenAndWritesNothing()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Read, Export));

        var result = await sut.SetStoredPermissionsAsync("Manager", [Read, Export], permission => permission == Read);

        result.IsFailure.Should().BeTrue();
        result.Errors[0].Code.Should().Be("UserAdministration.PrivilegeCeiling");
        result.Errors[0].Type.Should().Be(ErrorType.Forbidden);
        result.Errors[0].Message.Should().NotContain(Export, "the refusal names no permission");
        _store.Grants.Should().BeEmpty("a refused set writes nothing at all");
        _invalidator.Verify(x => x.InvalidateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_KeepingOrRemovingAPermissionTheCallerDoesNotHold_IsAllowed()
    {
        // The ceiling bounds escalation only: a grant already on the role may stay, or be taken away,
        // by an editor who does not hold it.
        await _store.GrantAsync("Manager", Read);
        await _store.GrantAsync("Manager", Export);
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Read, Export));

        var result = await sut.SetStoredPermissionsAsync("Manager", [Read], static _ => false);

        result.IsSuccess.Should().BeTrue();
        (await _store.GetPermissionsAsync("Manager")).Should().Equal(Read);
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_AddingOnlyPermissionsTheCallerHolds_Succeeds()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Export));

        var result = await sut.SetStoredPermissionsAsync("Manager", [Export], static _ => true);

        result.IsSuccess.Should().BeTrue();
        (await _store.GetPermissionsAsync("Manager")).Should().Equal(Export);
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_ForABlankRole_IsNotFoundRatherThanASilentWrite()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage));

        var result = await sut.SetStoredPermissionsAsync("   ", [Manage]);

        result.IsFailure.Should().BeTrue();
        result.Errors[0].Type.Should().Be(ErrorType.NotFound);
    }

    // -- One edit per role at a time (AUTH-204) --
    [Fact]
    public async Task SetStoredPermissionsAsync_RunsTheReadAndTheWritesInOneTransaction_UnderTheRolesLock()
    {
        await _store.GrantAsync("Manager", Read);
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Read, Export));

        var result = await sut.SetStoredPermissionsAsync("manager", [Export]);

        result.IsSuccess.Should().BeTrue();
        _transactions.Should().Be(1, "the diff's read and its grants and revokes are one unit");
        _lock.Verify(
            l => l.TryAcquireAsync("lock:permission-grants:role:MANAGER", It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "two spellings of one role must contend for one lock");
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_WhenAnotherSetHoldsTheRolesLock_AnswersBusyAndTouchesNothing()
    {
        await _store.GrantAsync("Manager", Read);
        _lock
            .Setup(l => l.TryAcquireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IAsyncDisposable?)null);
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Read, Export));

        var result = await sut.SetStoredPermissionsAsync("Manager", [Export]);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle();
        result.Errors[0].Code.Should().Be(PermissionRoleEditUnit.RoleBusyCode);
        result.Errors[0].Type.Should().Be(ErrorType.Conflict);
        _transactions.Should().Be(0);
        (await _store.GetPermissionsAsync("Manager")).Should().Equal(Read);
        _invalidator.Verify(x => x.InvalidateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_ReleasesTheRolesLock_EvenWhenTheStoreThrows()
    {
        var handle = new Mock<IAsyncDisposable>();
        _lock
            .Setup(l => l.TryAcquireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle.Object);
        var store = new Mock<IPermissionGrantStore>();
        store.Setup(s => s.GetPermissionsAsync("Manager", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection lost"));
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Read), store: store.Object);

        var act = () => sut.SetStoredPermissionsAsync("Manager", [Read]);

        await act.Should().ThrowAsync<InvalidOperationException>();
        handle.Verify(h => h.DisposeAsync(), Times.Once);
    }

    // ── A set never creates a role ──
    [Fact]
    public async Task SetStoredPermissionsAsync_ForAnUnknownRoleWithAnEmptySet_IsTheSameNotFoundAsGetRole()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage));

        var expected = await sut.GetRoleAsync("Ghost");
        var result = await sut.SetStoredPermissionsAsync("Ghost", []);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle();
        result.Errors[0].Code.Should().Be("Authorization.RoleNotFound");
        result.Errors[0].Type.Should().Be(ErrorType.NotFound);
        result.Errors[0].Should().BeEquivalentTo(expected.Errors[0], "a set answers an unknown role exactly as a read does");
        _invalidator.Verify(x => x.InvalidateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_ForAnUnknownRoleWithPermissions_IsNotFoundAndStoresNothing()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage));

        var result = await sut.SetStoredPermissionsAsync("Managre", [Manage]);

        result.IsFailure.Should().BeTrue();
        result.Errors[0].Code.Should().Be("Authorization.RoleNotFound");
        result.Errors[0].Type.Should().Be(ErrorType.NotFound);
        _store.Grants.Should().BeEmpty("a typo in the role name must not become a new role");
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_ForAnUnknownRoleWithAPermissionOutsideTheCatalog_IsNotFound()
    {
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage));

        var result = await sut.SetStoredPermissionsAsync("Ghost", ["x:y"]);

        result.Errors.Should().ContainSingle().Which.Code.Should().Be("Authorization.RoleNotFound");
        _store.Grants.Should().BeEmpty();
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_ForAConfiguredRoleWithNoGrantsYet_StillSucceeds()
    {
        var sut = CreateService(
            compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Read),
            knownRoles: ["Member"]);

        var result = await sut.SetStoredPermissionsAsync("Member", [Read]);

        result.IsSuccess.Should().BeTrue();
        (await _store.GetPermissionsAsync("Member")).Should().Equal(Read);
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_ForARoleKnownOnlyByItsStoredGrants_CanStillBeCleared()
    {
        await _store.GrantAsync("Auditor", Read);
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Read));

        var result = await sut.SetStoredPermissionsAsync("Auditor", []);

        result.IsSuccess.Should().BeTrue();
        (await _store.GetPermissionsAsync("Auditor")).Should().BeEmpty();
    }

    // Decision 5 of Store run 7: a removed row took its own stamps with it, so nothing said who removed it.
    [Fact]
    public async Task SetStoredPermissionsAsync_RecordsEachRemoval_WithTheOperator_AndNoAddition()
    {
        await _store.GrantAsync("Member", Read);
        await _store.GrantAsync("Member", Export);
        var sut = CreateService(
            compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Read, Export),
            knownRoles: ["Member"]);

        (await sut.SetStoredPermissionsAsync("member", [Manage, Read])).IsSuccess.Should().BeTrue();

        _trail.Verify(
            trail => trail.RecordWithNoteAsync(
                typeof(PermissionGrant).FullName!, "Member", "Deleted", OperatorId, "Permission", Export, It.IsAny<CancellationToken>()),
            Times.Once);
        _trail.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SetStoredPermissionsAsync_WhenTheTrailIsOff_StillRemoves()
    {
        _trail
            .Setup(trail => trail.RecordWithNoteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UserIdentifierType?>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        await _store.GrantAsync("Auditor", Read);
        var sut = CreateService(compiled: new PermissionRegistryBuilder().Grant("Manager", Manage, Read));

        (await sut.SetStoredPermissionsAsync("Auditor", [])).IsSuccess.Should().BeTrue();

        (await _store.GetPermissionsAsync("Auditor")).Should().BeEmpty();
    }

    private StoredPermissionRoleAdministrationService CreateService(
        PermissionRegistryBuilder compiled,
        IReadOnlyList<string>? knownRoles = null,
        IPermissionGrantStore? store = null)
    {
        var registry = compiled.Build();

        return new StoredPermissionRoleAdministrationService(
            registry,
            registry,
            store ?? _store,
            _cache,
            _invalidator.Object,
            Options.Create(new PermissionGrantSettings { KnownRoles = knownRoles ?? [] }),
            new PermissionRoleEditUnit(
                _dbContextFactory.Object,
                _lock.Object,
                _trail.Object,
                Mock.Of<ICurrentUserService>(user => user.UserId == OperatorId),
                NullLogger<PermissionRoleEditUnit>.Instance));
    }

    /// <summary>
    /// The store as a list of rows: idempotent grant, idempotent revoke, and the audit label kept so
    /// a test can prove the caller reaches the row.
    /// </summary>
    private sealed class FakeGrantStore : IPermissionGrantStore
    {
        private readonly List<PermissionGrant> _grants = [];

        public IReadOnlyList<PermissionGrant> Grants => _grants;

        public List<string?> GrantedBy { get; } = [];

        public Task<IReadOnlyList<PermissionGrant>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PermissionGrant>>([.. _grants]);

        public Task<IReadOnlyList<string>> GetPermissionsAsync(
            string role,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(
            [
                .. _grants
                    .Where(grant => string.Equals(grant.Role, role, StringComparison.OrdinalIgnoreCase))
                    .Select(grant => grant.Permission)
                    .Order(StringComparer.Ordinal)
            ]);

        public Task<Result> GrantAsync(
            string role,
            string permission,
            string? grantedBy = null,
            CancellationToken cancellationToken = default)
        {
            GrantedBy.Add(grantedBy);

            if (!_grants.Exists(grant =>
                    string.Equals(grant.Role, role, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(grant.Permission, permission, StringComparison.Ordinal)))
            {
                _grants.Add(PermissionGrant.Create(role, permission, DateTime.UnixEpoch).Value!);
            }

            return Task.FromResult(Result.Success());
        }

        public Task<Result> RevokeAsync(string role, string permission, CancellationToken cancellationToken = default)
        {
            _grants.RemoveAll(grant =>
                string.Equals(grant.Role, role, StringComparison.OrdinalIgnoreCase)
                && string.Equals(grant.Permission, permission, StringComparison.Ordinal));

            return Task.FromResult(Result.Success());
        }
    }

    /// <summary>The cached snapshot, set by hand so a test can pose the "compiled AND stored" case.</summary>
    private sealed class FakeGrantCache : IPermissionGrantCache
    {
        private static readonly HashSet<string> None = [];

        private readonly Dictionary<string, HashSet<string>> _byRole = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlySet<string> GetPermissions(string role) =>
            _byRole.TryGetValue(role, out var permissions) ? permissions : None;

        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Set(string role, params string[] permissions) =>
            _byRole[role] = [.. permissions];
    }
}
