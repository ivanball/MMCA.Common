using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using AwesomeAssertions;

namespace MMCA.Common.Aspire.Hosting.Tests;

/// <summary>
/// ASP-109: the data source wiring calls refuse a logical name that cannot bind. The name becomes one
/// segment of <c>DataSources__{name}__...</c>, so a blank name, a ':' or a '__' would nest the
/// connection string under some other key and the service would start with no named data source,
/// failing only at its first query. The AppHost now fails at model build instead.
/// </summary>
public sealed class DataSourceLogicalNameTests
{
    public static TheoryData<string> InvalidNames => new() { string.Empty, "   ", "Conference:Read", "Conference__Read" };

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public void WithSQLServerDataSource_AnUnbindableName_Throws(string logicalName)
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var service = Service(builder);
        var database = builder.AddSqlServer("sql").AddDatabase("db");

        var act = () => service.WithSQLServerDataSource(database, logicalName);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public void WithSqliteDataSource_AnUnbindableName_Throws(string logicalName)
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var service = Service(builder);

        var act = () => service.WithSqliteDataSource(logicalName, "C:/data/app.db");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void WithSqliteDataSource_ASingleSegmentName_IsAccepted()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var service = Service(builder);

        var act = () => service.WithSqliteDataSource("Conference", "C:/data/app.db");

        act.Should().NotThrow();
    }

    [Fact]
    public void WithSQLServerDataSource_ASingleSegmentName_IsAccepted()
    {
        var builder = DistributedApplication.CreateBuilder([]);
        var service = Service(builder);
        var database = builder.AddSqlServer("sql").AddDatabase("db");

        var act = () => service.WithSQLServerDataSource(database, "Conference");

        act.Should().NotThrow();
    }

    // AddResource rather than AddDotnetProject, which validates that the project file exists on disk.
    private static IResourceBuilder<DotnetProjectResource> Service(IDistributedApplicationBuilder builder) =>
        builder.AddResource(new DotnetProjectResource("svc", "."));
}
