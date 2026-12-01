using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using MMCA.Common.Application.Settings;

namespace MMCA.Common.Application.Tests.Settings;

public sealed class ModulesSettingsTests
{
    // ── IsModuleEnabled ──
    [Fact]
    public void IsModuleEnabled_WhenModuleExistsAndEnabled_ReturnsTrue()
    {
        var settings = new ModulesSettings
        {
            ["Catalog"] = new ModuleSettings { Enabled = true }
        };

        settings.IsModuleEnabled("Catalog").Should().BeTrue();
    }

    [Fact]
    public void IsModuleEnabled_WhenModuleExistsButDisabled_ReturnsFalse()
    {
        var settings = new ModulesSettings
        {
            ["Catalog"] = new ModuleSettings { Enabled = false }
        };

        settings.IsModuleEnabled("Catalog").Should().BeFalse();
    }

    [Fact]
    public void IsModuleEnabled_WhenModuleNotPresent_ReturnsFalse()
    {
        var settings = new ModulesSettings();

        settings.IsModuleEnabled("NonExistent").Should().BeFalse();
    }

    [Fact]
    public void IsModuleEnabled_WithDefaultModuleSettings_ReturnsTrue()
    {
        var settings = new ModulesSettings
        {
            ["Sales"] = new ModuleSettings()
        };

        settings.IsModuleEnabled("Sales").Should().BeTrue();
    }

    [Fact]
    public void IsModuleEnabled_IsCaseInsensitive()
    {
        var settings = new ModulesSettings
        {
            ["Catalog"] = new ModuleSettings { Enabled = true }
        };

        settings.IsModuleEnabled("catalog").Should().BeTrue("ModuleLoader matches module names OrdinalIgnoreCase");
    }

    // ── SectionName ──
    [Fact]
    public void SectionName_IsModules() =>
        ModulesSettings.SectionName.Should().Be("Modules");

    // ── Dictionary behavior ──
    [Fact]
    public void ModulesSettings_InheritsDictionaryBehavior()
    {
        var settings = new ModulesSettings
        {
            ["A"] = new ModuleSettings { Enabled = true },
            ["B"] = new ModuleSettings { Enabled = false }
        };

        settings.Should().HaveCount(2);
        settings.ContainsKey("A").Should().BeTrue();
    }

    // -- Comparer: module names match case-insensitively, like ModuleLoader --
    [Fact]
    public void ModulesSettings_MatchesModuleNamesCaseInsensitively()
    {
        var settings = new ModulesSettings { ["catalog"] = new ModuleSettings { Enabled = true } };

        settings.Comparer.Should().BeSameAs(StringComparer.OrdinalIgnoreCase);
        settings.IsModuleEnabled("Catalog").Should().BeTrue();
    }

    [Fact]
    public void ModulesSettings_BoundFromConfiguration_KeepsTheCaseInsensitiveComparer()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:catalog:Enabled"] = "true",
                ["Modules:SALES:Enabled"] = "false",
                ["Modules:SALES:RemoteDependencies:0"] = "Catalog",
            })
            .Build();

        var settings = configuration.GetSection(ModulesSettings.SectionName).Get<ModulesSettings>();

        settings.Should().NotBeNull();
        settings!.Comparer.Should().BeSameAs(StringComparer.OrdinalIgnoreCase);
        settings.IsModuleEnabled("Catalog").Should().BeTrue("the configuration key casing must not decide whether a module loads");
        settings.IsModuleEnabled("Sales").Should().BeFalse();
        settings.IsDependencyRemote("Sales", "catalog").Should().BeTrue();
    }

    [Fact]
    public void ModulesSettings_BoundIntoAnOptionsInstance_KeepsTheCaseInsensitiveComparer()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:catalog:Enabled"] = "true" })
            .Build();
        var settings = new ModulesSettings();

        configuration.GetSection(ModulesSettings.SectionName).Bind(settings);

        settings.Comparer.Should().BeSameAs(StringComparer.OrdinalIgnoreCase);
        settings.IsModuleEnabled("CATALOG").Should().BeTrue();
    }

    // ── ModuleSettings defaults ──
    [Fact]
    public void ModuleSettings_EnabledDefaultsToTrue() =>
        new ModuleSettings().Enabled.Should().BeTrue();
}
