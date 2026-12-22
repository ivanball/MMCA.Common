using System.Reflection.Emit;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Domain.EntityModel;

/// <summary>
/// The Create-factory gate's reviewed exemption list: an aggregate the application never creates (a
/// read-only or externally loaded one) is listed by full name and passes, the list cannot rot (an
/// entry that excuses nothing fails), and it excuses a missing factory only, never a wrong one.
/// </summary>
/// <remarks>
/// The aggregates are emitted into a runtime assembly, so no other rule that scans this test assembly
/// as a Domain layer meets them.
/// </remarks>
public sealed class AggregateFactoryExemptionTests
{
    private const string WithoutFactory = "Fixture.Orders.ImportedOrder";
    private const string WithFactory = "Fixture.Orders.Order";
    private const string WithBareFactory = "Fixture.Orders.BareOrder";
    private const string NotAnAggregate = "Fixture.Orders.OrderCalculator";

    private static readonly IArchitectureMap Clean = new DomainMap(Emit(WithoutFactory, WithFactory, NotAnAggregate));
    private static readonly IArchitectureMap WithAWrongReturnType = new DomainMap(Emit(WithoutFactory, WithBareFactory));

    [Fact]
    public void ListedAggregateWithNoFactory_Passes() =>
        FluentActions.Invoking(() => ArchitectureRules.AggregateRootsHaveResultFactory(Clean, [WithoutFactory]))
            .Should().NotThrow();

    [Fact]
    public void EmptyList_ReportsTheMissingFactory_AsTheRuleWithoutAListDoes()
    {
        var withEmptyList = MessageOf(() => ArchitectureRules.AggregateRootsHaveResultFactory(Clean, []));

        withEmptyList.Should().Contain($"{WithoutFactory}: no public static Create(...) factory").And.NotContain($"{WithFactory}:");
        withEmptyList.Should().Be(MessageOf(() => ArchitectureRules.AggregateRootsHaveResultFactory(Clean)));
    }

    [Theory]
    [InlineData("Fixture.Orders.RemovedOrder")]
    [InlineData(NotAnAggregate)]
    [InlineData("ImportedOrder")]
    [InlineData("Fixture.Orders")]
    // A removed or renamed type, a class that is no aggregate, a simple name and a namespace: none is
    // an aggregate's full name, so none may sit in the list (nor excuse anything through a prefix).
    public void EntryThatNamesNoAggregate_FailsAsStale(string entry) =>
        MessageOf(() => ArchitectureRules.AggregateRootsHaveResultFactory(Clean, [WithoutFactory, entry]))
            .Should().MatchRegex($@"(?<![\w.]){entry.Replace(".", @"\.", StringComparison.Ordinal)}(?![\w.])", "the stale entry is what has to be removed, so it is named");

    [Fact]
    public void EntryForAnAggregateThatHasAValidFactory_FailsAsStale() =>
        MessageOf(() => ArchitectureRules.AggregateRootsHaveResultFactory(Clean, [WithoutFactory, WithFactory]))
            .Should().Contain(WithFactory).And.NotContain(WithoutFactory, "that entry still excuses something");

    [Fact]
    public void ListedAggregateWhoseFactoryReturnsTheWrongType_StillFails() =>
        MessageOf(() => ArchitectureRules.AggregateRootsHaveResultFactory(WithAWrongReturnType, [WithoutFactory, WithBareFactory]))
            .Should().Contain($"{WithBareFactory}: Create(...) must return Result<BareOrder>");

    [Fact]
    public void BothConventionBases_ReadTheirListFromTheSubclass()
    {
        Action[] listed =
        [
            new AggregateProbe(Clean, [WithoutFactory]).AggregateRoots_ShouldHave_ResultReturningCreateFactory,
            new EntityProbe(Clean, [WithoutFactory]).AggregateRoots_ShouldHave_ResultReturningCreateFactory,
        ];
        Action[] stale =
        [
            new AggregateProbe(Clean, [WithoutFactory, WithFactory]).AggregateRoots_ShouldHave_ResultReturningCreateFactory,
            new EntityProbe(Clean, [WithoutFactory, WithFactory]).AggregateRoots_ShouldHave_ResultReturningCreateFactory,
        ];

        foreach (var fact in listed)
        {
            fact.Should().NotThrow();
        }

        foreach (var fact in stale)
        {
            MessageOf(fact).Should().Contain(WithFactory);
        }
    }

    [Fact]
    public void BothConventionBases_ExemptNothingByDefault()
    {
        Action[] facts =
        [
            new DefaultAggregateProbe(Clean).AggregateRoots_ShouldHave_ResultReturningCreateFactory,
            new DefaultEntityProbe(Clean).AggregateRoots_ShouldHave_ResultReturningCreateFactory,
        ];

        foreach (var fact in facts)
        {
            MessageOf(fact).Should().Contain(WithoutFactory);
        }
    }

    private static string MessageOf(Action rule) => rule.Should().Throw<XunitException>().Which.Message;

    /// <summary>Emits the named fixture types into a new runtime assembly.</summary>
    private static Assembly Emit(params string[] typeNames)
    {
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName($"FactoryFixture{Guid.NewGuid():N}"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("Fixtures");

        foreach (var name in typeNames)
        {
            var parent = string.Equals(name, NotAnAggregate, StringComparison.Ordinal) ? typeof(object) : typeof(AuditableAggregateRootEntity<int>);
            var type = module.DefineType(name, TypeAttributes.Public | TypeAttributes.Sealed, parent);

            if (string.Equals(name, WithFactory, StringComparison.Ordinal))
            {
                DefineCreate(type, typeof(Result<>).MakeGenericType(type));
            }
            else if (string.Equals(name, WithBareFactory, StringComparison.Ordinal))
            {
                DefineCreate(type, type);
            }

            type.CreateType();
        }

        return module.GetTypes()[0].Assembly;
    }

    private static void DefineCreate(TypeBuilder type, Type returnType)
    {
        var il = type.DefineMethod("Create", MethodAttributes.Public | MethodAttributes.Static, returnType, Type.EmptyTypes).GetILGenerator();
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
    }

    private sealed class DomainMap(Assembly domain) : ArchitectureMapBase
    {
        public override string RepoToken => "Fixture";

        protected override IEnumerable<LayerRef> DefineLayers() => [Module("Orders", Layer.Domain, domain)];
    }

    private sealed class AggregateProbe(IArchitectureMap map, IReadOnlyCollection<string> exempt) : AggregateConventionTestsBase
    {
        protected override IArchitectureMap Map => map;

        protected override IReadOnlyCollection<string> AggregatesWithoutCreatePath => exempt;
    }

    private sealed class EntityProbe(IArchitectureMap map, IReadOnlyCollection<string> exempt) : EntityConventionTestsBase
    {
        protected override IArchitectureMap Map => map;

        protected override IReadOnlyCollection<string> AggregatesWithoutCreatePath => exempt;
    }

    private sealed class DefaultAggregateProbe(IArchitectureMap map) : AggregateConventionTestsBase
    {
        protected override IArchitectureMap Map => map;
    }

    private sealed class DefaultEntityProbe(IArchitectureMap map) : EntityConventionTestsBase
    {
        protected override IArchitectureMap Map => map;
    }
}
