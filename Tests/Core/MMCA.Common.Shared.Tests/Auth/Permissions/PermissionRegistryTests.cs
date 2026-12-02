using AwesomeAssertions;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Shared.Tests.Auth.Permissions;

public sealed class PermissionRegistryTests
{
    private const string Manage = "sessions:manage";
    private const string Read = "sessions:read";

    // Role names are the app's vocabulary, not the framework's, so the test declares its own.
    private const string Manager = "Manager";
    private const string Member = "Member";
    private const string Guest = "Guest";

    // AUTH-401: the built registry shares the builder's sets, so a late grant would mutate it.
    [Fact]
    public void Grant_AfterBuild_Throws_AndLeavesTheBuiltRegistryUnchanged()
    {
        var builder = new PermissionRegistryBuilder().Grant(Manager, Read);
        var registry = builder.Build();

        var act = () => builder.Grant(Manager, Manage);

        act.Should().Throw<InvalidOperationException>();
        registry.HasPermission([Manager], Manage).Should().BeFalse();
        registry.HasPermission([Manager], Read).Should().BeTrue();
    }

    [Fact]
    public void Build_Twice_AnswersTheSame()
    {
        var builder = new PermissionRegistryBuilder().Grant(Manager, Read);

        var first = builder.Build();
        var second = builder.Build();

        second.HasPermission([Manager], Read).Should().BeTrue();
        first.HasPermission([Manager], Read).Should().BeTrue();
    }

    [Fact]
    public void HasPermission_WhenRoleGrantsPermission_ReturnsTrue()
    {
        var registry = new PermissionRegistryBuilder()
            .Grant(Manager, Manage, Read)
            .Build();

        registry.HasPermission([Manager], Manage).Should().BeTrue();
    }

    [Fact]
    public void HasPermission_WhenRoleDoesNotGrantPermission_ReturnsFalse()
    {
        var registry = new PermissionRegistryBuilder()
            .Grant(Member, Read)
            .Build();

        registry.HasPermission([Member], Manage).Should().BeFalse();
    }

    [Fact]
    public void HasPermission_IsCaseInsensitiveOnRole()
    {
        var registry = new PermissionRegistryBuilder()
            .Grant(Manager, Manage)
            .Build();

        registry.HasPermission(["manager"], Manage).Should().BeTrue();
    }

    [Fact]
    public void HasPermission_UnionsGrantsAcrossCalls()
    {
        // Simulates two modules each contributing grants for the same role.
        var registry = new PermissionRegistryBuilder()
            .Grant(Manager, Manage)
            .Grant(Manager, Read)
            .Build();

        registry.HasPermission([Manager], Manage).Should().BeTrue();
        registry.HasPermission([Manager], Read).Should().BeTrue();
    }

    [Fact]
    public void GetPermissions_ForUnknownRole_ReturnsEmptySet()
    {
        var registry = new PermissionRegistryBuilder().Build();

        registry.GetPermissions("Nobody").Should().BeEmpty();
    }

    [Fact]
    public void HasPermission_WithNoMatchingRole_ReturnsFalse()
    {
        var registry = new PermissionRegistryBuilder()
            .Grant(Manager, Manage)
            .Build();

        registry.HasPermission([Member, Guest], Manage).Should().BeFalse();
    }
}
