using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Localization;

/// <summary>
/// Self-tests for <see cref="ArchitectureRules.ReadConfiguredCultures"/> (C7), the reader behind
/// <see cref="AddedCultureTranslationTestsBase"/>: host settings files are JSON with comments and
/// trailing commas, the key may be absent, and lists merge across files.
/// </summary>
public sealed class AddedCultureRuleTests
{
    [Fact]
    public void Read_ReturnsTheConfiguredList_WithCommentsAndTrailingCommas()
    {
        using var repo = new TempRepo().Write(
            "Source/Host/appsettings.json",
            // Concatenated (no multi-line raw literal) to stay clear of MA0136.
            "{\n"
            + "  // the host's cultures\n"
            + "  \"Localization\": {\n"
            + "    /* default first */\n"
            + "    \"SupportedCultures\": [ \"en-US\", \"es\", \"fr\", ],\n"
            + "  },\n"
            + "}\n");

        var cultures = ArchitectureRules.ReadConfiguredCultures(repo.Root, ["Source/Host/appsettings.json"]);

        cultures.Should().Equal("en-US", "es", "fr");
    }

    [Fact]
    public void Read_IsEmpty_WhenTheKeyIsMissing()
    {
        using var repo = new TempRepo()
            .Write("a.json", """{ "Logging": { "LogLevel": { "Default": "Information" } } }""")
            .Write("b.json", """{ "Localization": { "Other": [ "fr" ] } }""");

        ArchitectureRules.ReadConfiguredCultures(repo.Root, ["a.json", "b.json"]).Should().BeEmpty();
    }

    [Fact]
    public void Read_MergesFilesInOrderOfFirstAppearance_CaseInsensitively()
    {
        using var repo = new TempRepo()
            .Write("appsettings.json", """{ "Localization": { "SupportedCultures": [ "en-US", "fr" ] } }""")
            .Write("appsettings.Production.json", """{ "Localization": { "SupportedCultures": [ "EN-us", "de", "FR" ] } }""");

        var cultures = ArchitectureRules.ReadConfiguredCultures(repo.Root, ["appsettings.json", "appsettings.Production.json"]);

        cultures.Should().Equal("en-US", "fr", "de");
    }

    [Fact]
    public void Read_TrimsAndDropsBlankAndNonStringEntries()
    {
        using var repo = new TempRepo()
            .Write("appsettings.json", """{ "Localization": { "SupportedCultures": [ " fr ", "", "   ", 7, null, "en-US" ] } }""");

        ArchitectureRules.ReadConfiguredCultures(repo.Root, ["appsettings.json"]).Should().Equal("fr", "en-US");
    }

    [Fact]
    public void Read_ThrowsOnAMissingFile()
    {
        using var repo = new TempRepo();

        var act = () => ArchitectureRules.ReadConfiguredCultures(repo.Root, ["absent.json"]);

        act.Should().Throw<FileNotFoundException>();
    }
}
