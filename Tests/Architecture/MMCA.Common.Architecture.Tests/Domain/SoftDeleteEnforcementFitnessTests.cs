using System.Reflection.Emit;
using System.Runtime.Loader;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Architecture.Tests.HardDeleteFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Domain;

/// <summary>
/// Self-test for the hard-delete fitness rule shipped in <c>MMCA.Common.Testing.Architecture</c>
/// (<see cref="SoftDeleteEnforcementTestsBase"/>). A rule that reads IL cannot be verified by
/// reading it, so this points a map at THIS assembly, which compiles the offending and the innocent
/// call sites side by side in <c>HardDeleteFixtures</c>, and pins all three behaviours: EF's erasing
/// members are caught, an allowlist entry silences exactly the type it names, and an ordinary
/// collection <c>Remove</c> is never mistaken for one. A C# compiler names <c>DbSet</c> as the owner of
/// an overridden <c>Remove</c>, so the calls that name EF Core's other entity-set types directly are
/// emitted into an assembly of their own.
/// </summary>
public sealed class SoftDeleteEnforcementFitnessTests
{
    private const string FixtureNamespace = "MMCA.Common.Architecture.Tests.HardDeleteFixtures";

    private readonly FixtureAssemblyMap _map = new();

    [Fact]
    public void HardDelete_OutsideTheAllowlist_IsFlagged()
    {
        var act = () => ArchitectureRules.HardDeletesOnlyInAllowedTypes(_map, []);

        act.Should().Throw<XunitException>()
            .WithMessage("*DbSetRemovingFixture.Purge calls *", "DbSet.Remove erases a row and must be reported");
    }

    [Fact]
    public void HardDelete_ReportsEveryErasingMember()
    {
        var act = () => ArchitectureRules.HardDeletesOnlyInAllowedTypes(_map, []);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain("DbSetRemovingFixture.Purge calls ", "DbSet.Remove is an erasing member");
        message.Should().Contain("DbSetRemovingFixture.PurgeMany calls ", "DbSet.RemoveRange is an erasing member");
        message.Should().Contain("ExecuteDeletingFixture.PurgeAsync calls ", "ExecuteDeleteAsync is an erasing member");
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore.DbContext")]
    [InlineData("Microsoft.EntityFrameworkCore.DbSet`1")]
    [InlineData("Microsoft.EntityFrameworkCore.Internal.InternalDbSet`1")]
    [InlineData("Microsoft.EntityFrameworkCore.ChangeTracking.LocalView`1")]
    public void RemoveNamingAnyEntitySetTypeOfEFCore_IsFlagged(string entitySetTypeName)
    {
        var caller = EmitRemoveCaller(entitySetTypeName);

        var act = () => ArchitectureRules.HardDeletesOnlyInAllowedTypes(new EmittedAssemblyMap(caller), []);

        act.Should().Throw<XunitException>($"{entitySetTypeName}.Remove erases a row")
            .Which.Message.Should().Contain("Emitted.EntitySetCaller.Erase calls ");
    }

    // A name EF Core does not declare matches no call, so the entry would silently check nothing.
    [Fact]
    public void EveryEntitySetTypeTheRuleLists_ExistsInEFCore()
    {
        var listed = (string[])typeof(ArchitectureRules)
            .GetField("EntitySetTypeNames", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

        listed.Should().NotBeEmpty();
        listed.Where(name => typeof(DbContext).Assembly.GetType(name) is null)
            .Should().BeEmpty("every listed entity-set type must be one EF Core declares, arity included");
    }

    [Fact]
    public void OrdinaryCollectionRemove_IsNotAHardDelete()
    {
        var act = () => ArchitectureRules.HardDeletesOnlyInAllowedTypes(_map, []);

        act.Should().Throw<XunitException>()
            .Which.Message.Should().NotContain(
                nameof(SoftDeletingFixture),
                "List<T>.Remove and the framework's own Delete() are not hard deletes");
    }

    [Fact]
    public void AllowlistedNamespace_SilencesTheRule()
    {
        var act = () => ArchitectureRules.HardDeletesOnlyInAllowedTypes(_map, [FixtureNamespace]);

        act.Should().NotThrow(
            "a namespace entry covers the purge types under it, which is how a repo records its reviewed erasure sites");
    }

    [Fact]
    public void AllowlistedType_SilencesOnlyThatType()
    {
        var allowed = $"{FixtureNamespace}.{nameof(DbSetRemovingFixture)}";

        var act = () => ArchitectureRules.HardDeletesOnlyInAllowedTypes(_map, [allowed]);

        var message = act.Should().Throw<XunitException>(
            "the ExecuteDelete fixture is still outside the allowlist").Which.Message;

        message.Should().NotContain(nameof(DbSetRemovingFixture));
        message.Should().Contain(nameof(ExecuteDeletingFixture));
    }

    // PER-4: the parameterless IgnoreQueryFilters() drops the Tenant filter too.
    [Fact]
    public void ParameterlessIgnoreQueryFilters_IsFlagged_InADirectCallAndAnAsyncBody()
    {
        var act = () => ArchitectureRules.NoParameterlessIgnoreQueryFilters(_map, []);

        var message = act.Should().Throw<XunitException>().Which.Message;

        message.Should().Contain(nameof(DropEveryFilterFixture));
        message.Should().Contain(".All ", "the direct call is reported at its method");
        message.Should().Contain("CountIncludingDeletedAsync", "an async body answers for the type that declares it");
    }

    [Fact]
    public void NamedIgnoreQueryFilters_IsNotFlagged()
    {
        var act = () => ArchitectureRules.NoParameterlessIgnoreQueryFilters(_map, []);

        act.Should().Throw<XunitException>()
            .Which.Message.Should().NotContain(
                nameof(NamedFilterFixture),
                "naming the SoftDelete filter keeps the Tenant filter in place");
    }

    [Fact]
    public void AllowlistedType_SilencesTheQueryFilterRule()
    {
        var act = () => ArchitectureRules.NoParameterlessIgnoreQueryFilters(
            _map, [$"{FixtureNamespace}.{nameof(DropEveryFilterFixture)}"]);

        act.Should().NotThrow("the allowlist entry covers the type and its compiler-generated state machine");
    }

    /// <summary>
    /// Emits <c>Emitted.EntitySetCaller.Erase</c>, whose body calls the one-argument <c>Remove</c> the
    /// named EF Core type itself declares, into an assembly file the rule can read.
    /// </summary>
    private static Assembly EmitRemoveCaller(string entitySetTypeName)
    {
        var definition = typeof(DbContext).Assembly.GetType(entitySetTypeName, throwOnError: true)!;
        var entitySet = definition.IsGenericTypeDefinition ? definition.MakeGenericType(typeof(FixtureEntity)) : definition;
        var remove = entitySet
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Single(method => method.Name == "Remove" && !method.IsGenericMethodDefinition && method.GetParameters().Length == 1);

        var name = $"EmittedCaller.{definition.Name.Replace('`', '_')}";
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(name)
            .DefineType("Emitted.EntitySetCaller", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var body = type.DefineMethod("Erase", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [entitySet, typeof(FixtureEntity)])
            .GetILGenerator();
        body.Emit(OpCodes.Ldarg_0);
        body.Emit(OpCodes.Ldarg_1);
        body.Emit(OpCodes.Callvirt, remove);
        body.Emit(OpCodes.Pop);
        body.Emit(OpCodes.Ret);
        type.CreateType();

        var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
        assembly.Save(path);
        return new AssemblyLoadContext(name).LoadFromAssemblyPath(path);
    }

    /// <summary>A map whose single layer is an emitted assembly.</summary>
    private sealed class EmittedAssemblyMap(Assembly emitted) : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() => [Framework(Layer.Infrastructure, emitted)];
    }

    /// <summary>A map whose single layer is this test assembly, so the rule scans the fixtures above.</summary>
    private sealed class FixtureAssemblyMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            Framework(Layer.Infrastructure, typeof(FixtureEntity).Assembly),
        ];
    }
}
