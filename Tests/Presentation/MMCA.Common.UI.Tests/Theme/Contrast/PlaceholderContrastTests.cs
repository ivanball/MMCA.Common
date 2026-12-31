using System.Globalization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using MMCA.Common.UI.Theme;
using MudBlazor;
using MudBlazor.Utilities;

namespace MMCA.Common.UI.Tests.Theme.Contrast;

/// <summary>
/// Placeholder text and the number beside a sorted column (WCAG 1.4.3). MudBlazor paints the first at
/// opacity .42 and the second in the disabled text colour, both about 2.6:1; the shipped <c>app.css</c>
/// raises them. The opacity is read from that file and the ratio computed on the colours a browser paints.
/// </summary>
public sealed partial class PlaceholderContrastTests
{
    private const double AaTextContrast = 4.5;

    public static TheoryData<string, bool> Backgrounds => new()
    {
        { nameof(Palette.Surface), false },
        { nameof(Palette.Background), false },
        { nameof(Palette.Surface), true },
        { nameof(Palette.Background), true },
    };

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public void Placeholder_MeetsTheAaTextContrast(string background, bool dark)
    {
        var palette = PaletteOf(dark);
        var under = PrimaryFillContrastTests.ToHex(Under(palette, background));
        var painted = PrimaryFillContrastTests.Composite(palette.TextPrimary.SetAlpha(PlaceholderOpacity()), under);

        PrimaryFillContrastTests.ContrastRatio(painted, under).Should().BeGreaterThanOrEqualTo(AaTextContrast);
    }

    [Theory]
    [MemberData(nameof(Backgrounds))]
    public void SortNumber_MeetsTheAaTextContrast(string background, bool dark)
    {
        AppCss().Should().MatchRegex(@"\.mud-sort-index\.mud-text-disabled\s*\{\s*color:\s*var\(--mud-palette-text-secondary\)");
        var palette = PaletteOf(dark);

        PrimaryFillContrastTests
            .ContrastRatio(PrimaryFillContrastTests.ToHex(palette.TextSecondary), PrimaryFillContrastTests.ToHex(Under(palette, background)))
            .Should().BeGreaterThanOrEqualTo(AaTextContrast);
    }

    private static Palette PaletteOf(bool dark) => dark ? MMCATheme.Instance.PaletteDark : MMCATheme.Instance.PaletteLight;

    private static MudColor Under(Palette palette, string background) =>
        background == nameof(Palette.Surface) ? palette.Surface : palette.Background;

    private static double PlaceholderOpacity()
    {
        var css = AppCss();
        css.Should().MatchRegex(@"::placeholder\s*\{\s*opacity:\s*var\(--mmca-placeholder-opacity\)");
        return double.Parse(OpacityToken.Match(css).Groups["value"].Value, CultureInfo.InvariantCulture);
    }

    private static string AppCss()
    {
        using var stream = typeof(PlaceholderContrastTests).Assembly.GetManifestResourceStream("app.css")
            ?? throw new InvalidOperationException("app.css must be embedded as a resource");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"--mmca-placeholder-opacity:\s*(?<value>[\d.]+)", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OpacityToken { get; }
}
