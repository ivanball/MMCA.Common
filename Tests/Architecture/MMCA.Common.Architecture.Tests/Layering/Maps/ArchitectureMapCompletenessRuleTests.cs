using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Layering.Maps;

/// <summary>
/// Adversarial coverage for <see cref="ArchitectureRules.ModuleProjectsAreMapped"/>. The map declares
/// one module, whose Domain is this assembly and whose Application is the Shared package, so the
/// project files each case writes carry those assembly names or a name the map does not have.
/// </summary>
public sealed class ArchitectureMapCompletenessRuleTests
{
    private const string MappedDomain = "MMCA.Common.Architecture.Tests";
    private const string MappedApplication = "MMCA.Common.Shared";

    [Fact]
    public void AMapThatNamesEveryModuleProject_Passes()
    {
        using var repo = MappedRepo();

        Check(repo).Should().NotThrow();
    }

    [Fact]
    public void AModuleMissingFromTheMap_Fails_NamingItsProjects()
    {
        using var repo = MappedRepo();
        repo.Write("Source/Modules/Billing/App.Billing.Domain/App.Billing.Domain.csproj", "<Project />");
        repo.Write("Source/Modules/Billing/App.Billing.API/App.Billing.API.csproj", "<Project />");

        var message = Check(repo).Should().Throw<Exception>().Which.Message;

        message.Should().Contain("Source/Modules/Billing/App.Billing.Domain/App.Billing.Domain.csproj");
        message.Should().Contain("App.Billing.API");
        message.Should().NotContain(MappedDomain + ".csproj", "a mapped project is no offender");
    }

    [Fact]
    public void AProjectUnderModules_ThatNamesNoLayer_StillFails()
    {
        using var repo = MappedRepo();
        repo.Write("Source/Modules/Sales/App.Sales.Reports/App.Sales.Reports.csproj", "<Project />");

        Check(repo).Should().Throw<Exception>().Which.Message.Should().Contain("App.Sales.Reports");
    }

    [Fact]
    public void ALayerProjectOutsideModules_Fails()
    {
        using var repo = MappedRepo();
        repo.Write("Source/Services/App.Sales.Contracts/App.Sales.Contracts.csproj", "<Project />");

        Check(repo).Should().Throw<Exception>().Which.Message.Should().Contain("App.Sales.Contracts");
    }

    [Theory]
    [InlineData("App.UI")]
    [InlineData("App.UI.Web")]
    [InlineData("App.Gateway")]
    [InlineData("App.Sales.Service")]
    [InlineData("App.Migrations.SqlServer.Sales")]
    [InlineData("Other.Sales.Domain")]
    public void AHostOrToolOutsideModules_IsIgnored(string project)
    {
        using var repo = MappedRepo();
        repo.Write($"Source/Hosts/{project}/{project}.csproj", "<Project />");

        Check(repo).Should().NotThrow();
    }

    [Fact]
    public void BuildOutput_IsNotRead()
    {
        using var repo = MappedRepo();
        repo.Write("Source/Modules/Sales/App.Sales.Domain/obj/App.Copied.Domain.csproj", "<Project />");

        Check(repo).Should().NotThrow();
    }

    [Fact]
    public void AReviewedProject_IsAllowed()
    {
        using var repo = MappedRepo();
        repo.Write("Source/Modules/Sales/App.Sales.UI/App.Sales.UI.csproj", "<Project />");

        Check(repo, "App.Sales.UI").Should().NotThrow();
    }

    [Theory]
    [InlineData("App.Gone.Domain")]
    [InlineData(MappedDomain)]
    public void AStaleReviewedEntry_Fails(string entry)
    {
        using var repo = MappedRepo();

        Check(repo, entry).Should().Throw<Exception>().Which.Message.Should().Contain(entry);
    }

    [Fact]
    public void ARepoWithNoModuleProject_Fails()
    {
        using var repo = new TempRepo();
        repo.Write("Source/App.Gateway/App.Gateway.csproj", "<Project />");

        Check(repo).Should().Throw<Exception>("a wrong root or a moved folder must not let the check pass unread");
    }

    private static TempRepo MappedRepo()
    {
        var repo = new TempRepo();
        repo.Write($"Source/Modules/Sales/{MappedDomain}/{MappedDomain}.csproj", "<Project />");
        repo.Write($"Source/Modules/Sales/{MappedApplication}/{MappedApplication}.csproj", "<Project />");
        return repo;
    }

    private static Action Check(TempRepo repo, params string[] reviewed) =>
        () => ArchitectureRules.ModuleProjectsAreMapped(new SalesMap(), repo.Root, reviewed);

    private sealed class SalesMap : ArchitectureMapBase
    {
        public override string RepoToken => "App";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            Module("Sales", Layer.Domain, typeof(ArchitectureMapCompletenessRuleTests).Assembly),
            Module("Sales", Layer.Application, typeof(Shared.Abstractions.Result).Assembly),
        ];
    }
}
