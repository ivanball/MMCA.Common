using MMCA.Common.Shared.Globalization;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Ui;

/// <summary>
/// Asserts the framework's own <c>.resx</c> resources fully translate every supported non-default culture
/// (ADR-027). The required-culture set is derived from <see cref="SupportedCultures.FrameworkCultures"/> (today: Spanish,
/// <c>es</c>), the cultures the framework itself translates; a culture a host adds through configuration is
/// covered by that host's <c>AddedCultureTranslationTestsBase</c> subclass, not here.
/// </summary>
public sealed class LocalizationResourceTests : LocalizationResourceTestsBase
{
    protected override IReadOnlyCollection<string> RequiredCultures =>
        SupportedCultures.FrameworkCultures
            .Where(c => !string.Equals(c, SupportedCultures.Default, StringComparison.Ordinal))
            .ToList();

    // Non-vacuous floor: ErrorResources (API), SharedResource + MudTranslations (UI). A wrong scan
    // root or repo re-layout can no longer let the gate pass having checked nothing.
    protected override int MinimumBaseResources => 3;
}
