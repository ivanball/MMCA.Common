using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.HostSettings;

/// <summary>
/// Runs <see cref="DesignTimeFactoryHostSettingsTestsBase"/> over the factory of the MigrationsSample
/// project, which is loaded from its build output as a consumer's is: the Sales database, with the change
/// history and the webhook subscriptions and without the recurring jobs. Each test writes the settings of the
/// host beside it. The probe is private, so xUnit never collects its inherited fact.
/// </summary>
public sealed class DesignTimeFactoryHostSettingsTestsBaseTests : IDisposable
{
    private const string SampleName = "MMCA.Common.Architecture.Tests.MigrationsSample";
    private const string Host = "Source/Services/App.Sales.Service";

    private readonly TempRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    // The jobs table belongs to the default database, so an enabled scheduler asks nothing of this factory.
    [Fact]
    public void SettingsThatAgreeWithTheFactory_Pass_InEveryEnvironment()
    {
        WriteSettings("appsettings.json", """{ "AuditTrail": { "Enabled": true }, "Scheduler": { "Enabled": true } }""");
        WriteSettings("appsettings.Production.json", """{ "AuditTrail": { "RetentionDays": 30 } }""");

        Fact().Should().NotThrow();
    }

    [Fact]
    public void AFlagTheHostHasNoSettingFor_IsRed_AndNamesProjectFlagSettingAndFile()
    {
        WriteSettings("appsettings.json", """{ "Scheduler": { "Enabled": true } }""");

        Fact().Should().Throw<XunitException>().Which.Message.Should().Contain(
            $"{SampleName}: EnableAuditTrail is True on the design-time factory of the Sales database, "
            + $"but AuditTrail:Enabled is False in appsettings.json of {Host}");
    }

    [Fact]
    public void ASettingOffInOneEnvironmentOnly_IsRed_AndNamesOnlyThatEnvironmentsFiles()
    {
        WriteSettings("appsettings.json", """{ "AuditTrail": { "Enabled": true } }""");
        WriteSettings("appsettings.Development.json", """{ "AuditTrail": { "Enabled": true } }""");
        WriteSettings("appsettings.Staging.json", """{ "AuditTrail": { "Enabled": false } }""");

        var message = Fact().Should().Throw<XunitException>().Which.Message;

        message.Should().Contain(
            $"{SampleName}: EnableAuditTrail is True on the design-time factory of the Sales database, "
            + $"but AuditTrail:Enabled is False in appsettings.json + appsettings.Staging.json of {Host}");
        message.Should().NotContain("Development").And.NotContain($"in appsettings.json of {Host}");
    }

    [Fact]
    public void AFeatureOfAnotherDatabase_IsRed_ForTheFactoryThatHasItsTable()
    {
        WriteSettings("appsettings.json", """
            { "AuditTrail": { "Enabled": true }, "Webhooks": { "Enabled": true, "DataSourceName": "Reports" } }
            """);

        Fact(DesignTimeFactoryFlag.AuditTrail, DesignTimeFactoryFlag.Webhooks)
            .Should().Throw<XunitException>().Which.Message.Should().Contain(
                $"{SampleName}: EnableWebhooks is True on the design-time factory of the Sales database, "
                + $"but Webhooks:Enabled is True for the Reports database in appsettings.json of {Host}");
    }

    [Fact]
    public void AFeatureOfThisDatabase_IsRed_ForAFactoryWithoutItsTable()
    {
        WriteSettings("appsettings.json", """
            { "AuditTrail": { "Enabled": true }, "Scheduler": { "Enabled": true, "DataSourceName": "Sales" } }
            """);

        Fact().Should().Throw<XunitException>().Which.Message.Should().Contain(
            $"{SampleName}: EnableScheduler is False on the design-time factory of the Sales database, "
            + $"but Scheduler:Enabled is True for the Sales database in appsettings.json of {Host}");
    }

    // An app may keep the webhook table ahead of the switch, so the flag counts only for one that asks.
    [Fact]
    public void TheWebhooksFlag_IsCompared_OnlyWhenIncluded()
    {
        WriteSettings("appsettings.json", """{ "AuditTrail": { "Enabled": true } }""");

        Fact().Should().NotThrow("webhooks are not among the default flags");
        Fact(DesignTimeFactoryFlag.Webhooks).Should().Throw<XunitException>().Which.Message.Should().Contain(
            $"{SampleName}: EnableWebhooks is True on the design-time factory of the Sales database, "
            + $"but Webhooks:Enabled is False for the Default database in appsettings.json of {Host}");

        WriteSettings("appsettings.json", """{ "Webhooks": { "Enabled": true, "DataSourceName": "Sales" } }""");
        Fact(DesignTimeFactoryFlag.Webhooks).Should().NotThrow();
    }

    [Fact]
    public void AMigrationsProjectThatIsNotBuilt_IsRed_AndSaysHowToHaveItBuilt()
    {
        WriteSettings("appsettings.json", """{ "AuditTrail": { "Enabled": true } }""");

        var act = new Probe(_repo.Root, [("Source/Hosting/App.Migrations.Unbuilt", Host)]).FactoryFlags_MatchTheHostSettings_InEveryEnvironment;

        act.Should().Throw<XunitException>().Which.Message.Should()
            .Contain("Source/Hosting/App.Migrations.Unbuilt must be built before this test")
            .And.Contain("ReferenceOutputAssembly=\"false\"")
            .And.Contain("App.Migrations.Unbuilt.dll");
    }

    [Fact]
    public void NoMigrationsProjectNamed_IsRed()
    {
        var act = new Probe(_repo.Root, []).FactoryFlags_MatchTheHostSettings_InEveryEnvironment;

        act.Should().Throw<XunitException>().Which.Message.Should().Contain("at least one migrations project must be named");
    }

    [Fact]
    public void SettingsWithCommentsAndTrailingCommas_AreRead()
    {
        WriteSettings("appsettings.json",
            "{ // The change history is kept in every database.\n" +
            """ "AuditTrail": { "Enabled": true, /* days */ "RetentionDays": 30, }, } """);

        Fact().Should().NotThrow();
    }

    [Fact]
    public void FactoryMaps_AnswersForOneTable()
    {
        var probe = SampleProbe();

        probe.Maps(DesignTimeFactoryFlag.AuditTrail).Should().BeTrue();
        probe.Maps(DesignTimeFactoryFlag.Scheduler).Should().BeFalse();
    }

    private Action Fact(params DesignTimeFactoryFlag[] flags) => SampleProbe(flags).FactoryFlags_MatchTheHostSettings_InEveryEnvironment;

    // The sample stays where it is built, so the scratch repository reaches it by a relative path.
    private Probe SampleProbe(params DesignTimeFactoryFlag[] flags)
    {
        var sample = Path.Combine(ArchitectureMapBase.FindRepoRoot("MMCA.Common.slnx"), "Tests", "Architecture", SampleName);
        return new Probe(_repo.Root, [(Path.GetRelativePath(_repo.Root, sample), Host)], flags);
    }

    private void WriteSettings(string fileName, string json) => _repo.Write($"{Host}/{fileName}", json);

    private sealed class Probe(
        string repoRoot,
        IReadOnlyList<(string MigrationsProject, string Host)> projects,
        params DesignTimeFactoryFlag[] flags) : DesignTimeFactoryHostSettingsTestsBase
    {
        protected override string RepoRoot => repoRoot;

        protected override IReadOnlyList<(string MigrationsProject, string Host)> MigrationsProjects => projects;

        protected override IReadOnlyList<DesignTimeFactoryFlag> Flags => flags.Length == 0 ? base.Flags : flags;

        public bool Maps(DesignTimeFactoryFlag flag) => FactoryMaps(projects[0].MigrationsProject, flag);
    }
}
