namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Keeps the tenants a browser host names by address (<c>BrowserHostTenants:Hosts</c>) in step with the
/// tenants its API host declares (<c>Tenancy:Tenants</c>), both as the hosts read them in Development. A
/// tenant only the browser host knows is refused on every call, and one it leaves out cannot be browsed.
/// Also pins that nothing hands the browser host the one fixed tenant of the retired <c>Api:TenantId</c>.
/// </summary>
public abstract class BrowserHostTenantSettingsTestsBase
{
    private const string RetiredSetting = "Api:TenantId";

    /// <summary>The repository root, usually <see cref="ArchitectureMapBase.FindRepoRoot"/>.</summary>
    protected abstract string RepoRoot { get; }

    /// <summary>The folder of the browser host below <see cref="RepoRoot"/>.</summary>
    protected abstract string BrowserHost { get; }

    /// <summary>The folder of the API host below <see cref="RepoRoot"/>.</summary>
    protected abstract string ApiHost { get; }

    /// <summary>Every tenant the API declares has exactly one address in Development, and no address names another.</summary>
    [Fact]
    public void Development_NamesEachTenantOfTheApi_ExactlyOnce()
    {
        var api = HostSettingsFiles.Children(HostSettingsFiles.Development(Path.Combine(RepoRoot, ApiHost)), "Tenancy:Tenants");
        var browser = HostSettingsFiles.Development(Path.Combine(RepoRoot, BrowserHost));
        var named = HostSettingsFiles.Children(browser, "BrowserHostTenants:Hosts")
            .Select(entry => browser.GetValueOrDefault($"BrowserHostTenants:Hosts:{entry}:Tenant"))
            .ToList();

        api.Should().NotBeEmpty("Tenancy:Tenants of {0} declares the tenants to compare with", ApiHost);
        named.Should().BeEquivalentTo(
            api,
            "BrowserHostTenants:Hosts of {0} names each tenant of Tenancy:Tenants of {1} once, and no other",
            BrowserHost,
            ApiHost);
    }

    /// <summary>
    /// No settings file of either host has <c>Api:TenantId</c>, and an <c>*.AppHost</c> project in
    /// <c>Source/Hosting</c>, where there is one, does not hand it out.
    /// </summary>
    [Fact]
    public void RetiredTenantSetting_IsHandedOutNowhere()
    {
        var settingsFiles = new[] { BrowserHost, ApiHost }
            .SelectMany(host => Directory.GetFiles(Path.Combine(RepoRoot, host), "appsettings*.json"))
            .Where(file => HostSettingsFiles.Read(file).ContainsKey(RetiredSetting));

        var hosting = Path.Combine(RepoRoot, "Source", "Hosting");
        var appHostSources = (Directory.Exists(hosting) ? Directory.GetDirectories(hosting, "*.AppHost") : [])
            .SelectMany(appHost => Directory.GetFiles(appHost, "*.cs"))
            .Where(NamesTheRetiredSetting);

        ArchitectureAssert.NoViolations(
            settingsFiles.Concat(appHostSources).Select(file => Path.GetRelativePath(RepoRoot, file)),
            $"The browser host names the tenant from the visitor's address; {RetiredSetting} is retired");
    }

    private static bool NamesTheRetiredSetting(string sourceFile)
    {
        var source = File.ReadAllText(sourceFile);
        return source.Contains(RetiredSetting, StringComparison.OrdinalIgnoreCase)
            || source.Contains(RetiredSetting.Replace(":", "__", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
    }
}
