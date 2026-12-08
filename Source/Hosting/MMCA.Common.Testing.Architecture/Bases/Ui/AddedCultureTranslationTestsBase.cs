namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Consumer-side translation gate for the cultures a host adds beyond the framework's own (ADR-027):
/// every culture a host settings file lists under <c>Localization:SupportedCultures</c> that the
/// framework does not ship must translate every framework resource the host renders, and every one of
/// the host's own <c>.resx</c> resources. The framework's coverage gate stays scoped to the framework's
/// cultures; this base covers what a host adds. Vacuous while no settings file adds a culture.
/// </summary>
public abstract class AddedCultureTranslationTestsBase
{
    /// <summary>The solution file marking the repo root, e.g. <c>MMCA.ADC.slnx</c>.</summary>
    protected abstract string SolutionFileName { get; }

    /// <summary>The settings files the hosts read the culture list from, relative to the repo root.</summary>
    protected abstract IReadOnlyCollection<string> HostSettingsFiles { get; }

    /// <summary>The framework's own cultures: return <c>SupportedCultures.FrameworkCultures</c>.</summary>
    protected abstract IReadOnlyCollection<string> FrameworkCultures { get; }

    /// <summary>
    /// Each framework resource anchor the host renders mapped to the host's anchors that translate it,
    /// for example <c>typeof(ErrorResources)</c> to the type registered with
    /// <c>AddErrorResources&lt;T&gt;</c>, and <c>typeof(SharedResource)</c> and
    /// <c>typeof(MudTranslations)</c> to the types registered with <c>AddUiResourceTranslations</c>.
    /// </summary>
    protected abstract IReadOnlyDictionary<Type, IReadOnlyCollection<Type>> FrameworkResourceTranslations { get; }

    [Fact]
    public void HostSettingsFiles_ShouldAll_Exist()
    {
        var repoRoot = ArchitectureMapBase.FindRepoRoot(SolutionFileName);
        var missing = HostSettingsFiles
            .Where(file => !File.Exists(Path.Combine(repoRoot, file)))
            .Order(StringComparer.Ordinal)
            .Select(static file => $"  - {file}");

        ArchitectureAssert.NoViolations(missing, "every host settings file named for the culture gate must exist");
    }

    [Fact]
    public void AddedCultures_ShouldTranslate_EveryFrameworkResource() =>
        ArchitectureRules.FrameworkResourcesAreTranslated(AddedCultures(), FrameworkResourceTranslations);

    [Fact]
    public void AddedCultures_ShouldTranslate_TheHostsOwnResources() =>
        ArchitectureRules.ResourceTranslationsAreComplete(AddedCultures());

    /// <summary>The configured cultures whose language the framework does not translate.</summary>
    private List<string> AddedCultures()
    {
        var repoRoot = ArchitectureMapBase.FindRepoRoot(SolutionFileName);
        var frameworkLanguages = FrameworkCultures.Select(LanguageOf).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return
        [
            .. ArchitectureRules.ReadConfiguredCultures(
                    repoRoot,
                    HostSettingsFiles.Where(file => File.Exists(Path.Combine(repoRoot, file))))
                .Where(culture => !frameworkLanguages.Contains(LanguageOf(culture))),
        ];
    }

    private static string LanguageOf(string culture)
    {
        var separator = culture.IndexOf('-', StringComparison.Ordinal);
        return separator < 0 ? culture : culture[..separator];
    }
}
