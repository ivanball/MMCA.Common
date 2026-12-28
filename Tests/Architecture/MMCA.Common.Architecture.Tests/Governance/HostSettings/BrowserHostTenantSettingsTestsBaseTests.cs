using System.Globalization;
using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.HostSettings;

/// <summary>
/// Runs <see cref="BrowserHostTenantSettingsTestsBase"/> over a scratch repository with the settings of a
/// browser host and of its API. The probe is private, so xUnit never collects its inherited facts.
/// </summary>
public sealed class BrowserHostTenantSettingsTestsBaseTests : IDisposable
{
    private const string WebFolder = "Source/Hosts/UI/App.UI.Web";
    private const string ApiFolder = "Source/Hosts/App.WebAPI";
    private const string TwoTenants = """{ "Tenancy": { "Tenants": { "acme": { }, "globex": { "DisplayName": "Globex" } } } }""";

    private readonly TempRepo _repo = new();

    public BrowserHostTenantSettingsTestsBaseTests()
    {
        _repo.Write($"{ApiFolder}/appsettings.json", TwoTenants);
        _repo.Write($"{WebFolder}/appsettings.json", Addresses("acme", "globex"));
    }

    public void Dispose() => _repo.Dispose();

    [Fact]
    public void HostsThatNameTheSameTenants_Pass()
    {
        Tenants().Should().NotThrow();
        RetiredSetting().Should().NotThrow("neither host has it, and a repository need not have an AppHost");
    }

    // Tenants and local addresses are usually Development data.
    [Fact]
    public void TheDevelopmentFiles_CountOnBothSides()
    {
        _repo.Write($"{ApiFolder}/appsettings.Development.json", """{ "Tenancy": { "Tenants": { "initech": { } } } }""");
        Tenants().Should().Throw<XunitException>().WithMessage("*initech*");

        _repo.Write($"{WebFolder}/appsettings.json", "{ }");
        _repo.Write($"{WebFolder}/appsettings.Development.json", Addresses("acme", "globex", "initech"));
        Tenants().Should().NotThrow();
    }

    [Theory]
    [InlineData("hooli", "acme", "globex", "hooli")]
    [InlineData("globex", "acme")]
    public void ATenantOnlyOneSideKnows_IsRed_AndNamed(string tenant, params string[] addressed)
    {
        _repo.Write($"{WebFolder}/appsettings.json", Addresses(addressed));

        Tenants().Should().Throw<XunitException>().Which.Message.Should()
            .Contain(tenant)
            .And.Contain($"BrowserHostTenants:Hosts of {WebFolder} names each tenant of Tenancy:Tenants of {ApiFolder} once, and no other");
    }

    [Fact]
    public void ATenantNamedTwice_IsRed()
    {
        _repo.Write($"{WebFolder}/appsettings.json", Addresses("acme", "globex", "acme"));

        Tenants().Should().Throw<XunitException>().Which.Message.Should().Contain("acme").And.Contain("once, and no other");
    }

    // Two empty lists agree, so without this the fact would pass for a misspelled section or folder.
    [Fact]
    public void AnApiWithoutATenant_IsRed_EvenWhenTheBrowserHostNamesNone()
    {
        _repo.Write($"{ApiFolder}/appsettings.json", """{ "Tenancy": { "Enabled": true } }""");
        _repo.Write($"{WebFolder}/appsettings.json", "{ }");

        Tenants().Should().Throw<XunitException>().Which.Message.Should()
            .Contain($"Tenancy:Tenants of {ApiFolder} declares the tenants to compare with");
    }

    [Theory]
    [InlineData(WebFolder, "appsettings.json")]
    [InlineData(WebFolder, "appsettings.Production.json")]
    [InlineData(ApiFolder, "appsettings.json")]
    [InlineData(ApiFolder, "appsettings.Development.json")]
    public void TheRetiredSetting_InAnySettingsFileOfEitherHost_IsRed_AndTheFileNamed(string host, string fileName)
    {
        _repo.Write($"{host}/{fileName}", """{ "Api": { "TenantId": "acme" } }""");

        RetiredSetting().Should().Throw<XunitException>().Which.Message.Replace('\\', '/').Should()
            .Contain($"{host}/{fileName}").And.Contain("Api:TenantId is retired");
    }

    [Theory]
    [InlineData("""web.WithEnvironment("Api__TenantId", "acme");""")]
    [InlineData("""web.WithEnvironment(context => context.Set("Api:TenantId", "acme"));""")]
    public void TheRetiredSetting_HandedOutByTheAppHost_IsRed_AndTheSourceNamed(string line)
    {
        _repo.Write("Source/Hosting/App.AppHost/Program.cs", """web.WithEnvironment("Api__BaseAddress", api);""");
        RetiredSetting().Should().NotThrow("another setting of the same section is not the retired one");

        _repo.Write("Source/Hosting/App.AppHost/WebHost.cs", line);

        RetiredSetting().Should().Throw<XunitException>().Which.Message.Replace('\\', '/').Should()
            .Contain("Source/Hosting/App.AppHost/WebHost.cs").And.NotContain("Program.cs");
    }

    [Fact]
    public void SettingsWithCommentsAndTrailingCommas_AreRead()
    {
        _repo.Write($"{ApiFolder}/appsettings.json",
            "{ // Who may sign in here.\n" +
            """ "Tenancy": { "Tenants": { "acme": { }, /* new */ "globex": { }, }, }, } """);
        _repo.Write($"{WebFolder}/appsettings.json",
            """ { "BrowserHostTenants": { """ +
            """ "Hosts": [ """ +
            """ { "Host": "acme.localhost", "Tenant": "acme", }, // the first customer """ + "\n" +
            """ { "Host": "globex.localhost", "Tenant": "globex" }, ], }, } """);

        Tenants().Should().NotThrow();
        RetiredSetting().Should().NotThrow();
    }

    private static string Addresses(params string[] tenants)
    {
        var hosts = tenants.Select(static (tenant, index) =>
            $$"""{ "Host": "{{tenant}}{{index.ToString(CultureInfo.InvariantCulture)}}.localhost", "Tenant": "{{tenant}}" }""");
        return $$"""{ "BrowserHostTenants": { "Hosts": [ {{string.Join(", ", hosts)}} ] } }""";
    }

    private Action Tenants() => new Probe(_repo.Root).Development_NamesEachTenantOfTheApi_ExactlyOnce;

    private Action RetiredSetting() => new Probe(_repo.Root).RetiredTenantSetting_IsHandedOutNowhere;

    private sealed class Probe(string repoRoot) : BrowserHostTenantSettingsTestsBase
    {
        protected override string RepoRoot => repoRoot;

        protected override string BrowserHost => WebFolder;

        protected override string ApiHost => ApiFolder;
    }
}
