using System.Text.RegularExpressions;
using AwesomeAssertions;
using Bunit;
using MudBlazor;
using MudBlazor.Services;
using Xunit;

namespace MMCA.Common.Testing.UI.Theming;

/// <summary>
/// Palette-token fitness function (rubric section 20): every <c>var(--mud-palette-...)</c> an
/// application's stylesheets reference must name a CSS variable MudBlazor actually defines. CSS fails
/// silently on an undefined variable (the property falls back to its initial value, so a background
/// turns transparent), so a misspelled token such as <c>--mud-palette-background-grey</c> (MudBlazor
/// defines only <c>--mud-palette-background-gray</c>) ships unnoticed unless something checks it.
/// <para>
/// The allowed set is never a hand list: it is read from MudBlazor's own output, by rendering
/// <see cref="MudThemeProvider"/> in bUnit (light and dark) and collecting every
/// <c>--mud-palette-*</c> variable its <c>:root</c> block declares (<see cref="MudBlazorPaletteVariables"/>).
/// A MudBlazor upgrade that renames or drops a variable therefore fails the gate in the consumer
/// that still references it.
/// </para>
/// <para>
/// Authored once here and re-run as a thin subclass in each repo, which supplies its
/// <see cref="RepoRoot"/>. Every <c>.css</c> file (scoped <c>.razor.css</c> included) under
/// <see cref="StylesheetRoots"/> is scanned, skipping build output and vendored trees (<c>bin</c>,
/// <c>obj</c>, <c>node_modules</c>, <c>wwwroot/lib</c>); CSS comments are ignored, so prose that names
/// a wrong token does not count. A reviewed exception goes into <see cref="AllowedUndefinedVariables"/>,
/// and an entry that no longer matches an undefined reference fails the gate, so the list cannot
/// outlive the reason it was added.
/// </para>
/// </summary>
public abstract partial class MudPaletteVariableTestsBase
{
    /// <summary>The prefix of every MudBlazor palette variable.</summary>
    public const string PaletteVariablePrefix = "--mud-palette-";

    private static readonly Lazy<IReadOnlySet<string>> DefinedVariables = new(() => RenderPaletteVariables());

    private static readonly string[] SkippedDirectoryNames = ["bin", "obj", "node_modules", ".git"];

    /// <summary>
    /// The repository root to scan, normally
    /// <c>ArchitectureMapBase.FindRepoRoot("&lt;Repo&gt;.slnx")</c>.
    /// </summary>
    protected abstract string RepoRoot { get; }

    /// <summary>The directories scanned. Defaults to <c>Source</c> under <see cref="RepoRoot"/>.</summary>
    protected virtual IReadOnlyCollection<string> StylesheetRoots => [Path.Combine(RepoRoot, "Source")];

    /// <summary>
    /// The fewest stylesheets the scan must reach, so a moved root cannot pass vacuously. Defaults to 1.
    /// </summary>
    protected virtual int MinimumStylesheets => 1;

    /// <summary>
    /// Reviewed exemptions: full variable names (for example <c>--mud-palette-brand-accent</c>, a
    /// variable the application declares itself) that may be referenced although MudBlazor does not
    /// define them. Empty by default.
    /// </summary>
    protected virtual IReadOnlyCollection<string> AllowedUndefinedVariables => [];

    /// <summary>
    /// Gets every <c>--mud-palette-*</c> variable MudBlazor's <see cref="MudThemeProvider"/> declares,
    /// in light and in dark mode, read from its rendered output. Rendered once per test process.
    /// </summary>
    /// <returns>The defined variable names, prefix included.</returns>
    public static IReadOnlySet<string> MudBlazorPaletteVariables() => DefinedVariables.Value;

    /// <summary>
    /// Scans the stylesheets under <paramref name="roots"/> for <c>var(--mud-palette-...)</c> references
    /// that are not in <paramref name="definedVariables"/>.
    /// </summary>
    /// <param name="roots">The directories to scan recursively.</param>
    /// <param name="definedVariables">The variable names that exist.</param>
    /// <returns>
    /// The number of stylesheets scanned and every undefined reference, as
    /// <c>root-relative/path.css:line --mud-palette-name</c> with forward slashes.
    /// </returns>
    public static MudPaletteScanResult FindUndefinedPaletteReferences(
        IEnumerable<string> roots,
        IReadOnlySet<string> definedVariables)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(definedVariables);

        var scanned = 0;
        var undefined = new List<MudPaletteReference>();
        foreach (var root in roots)
        {
            foreach (var file in EnumerateStylesheets(root))
            {
                scanned++;
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                undefined.AddRange(UndefinedReferencesIn(relative, File.ReadAllText(file), definedVariables));
            }
        }

        return new MudPaletteScanResult(scanned, undefined);
    }

    [Fact]
    public void MudBlazorPaletteVariables_AreReadFromTheRenderedThemeProvider() =>
        MudBlazorPaletteVariables().Should().Contain(
            $"{PaletteVariablePrefix}primary",
            "the allowed set is read from MudThemeProvider's output; an empty or primary-less set means the render or the parse broke");

    [Fact]
    public void Stylesheets_ReferenceOnlyPaletteVariablesMudBlazorDefines()
    {
        var scan = FindUndefinedPaletteReferences(StylesheetRoots, MudBlazorPaletteVariables());

        scan.StylesheetsScanned.Should().BeGreaterThanOrEqualTo(
            MinimumStylesheets,
            "the scan must reach the application's stylesheets, or the palette guard passes without reading anything");

        var violations = scan.UndefinedReferences
            .Where(reference => !AllowedUndefinedVariables.Contains(reference.Variable, StringComparer.Ordinal))
            .Select(reference => reference.ToString())
            .ToList();

        violations.Should().BeEmpty(
            "CSS resolves an undefined variable to nothing, so the declaration silently drops (a background turns transparent); use a name MudBlazor defines or add a reviewed entry to AllowedUndefinedVariables; undefined: {0}",
            string.Join("; ", violations));
    }

    [Fact]
    public void AllowList_HasNoStaleEntries()
    {
        var scan = FindUndefinedPaletteReferences(StylesheetRoots, MudBlazorPaletteVariables());
        var referenced = scan.UndefinedReferences.Select(reference => reference.Variable).ToHashSet(StringComparer.Ordinal);

        var stale = AllowedUndefinedVariables
            .Where(entry => !referenced.Contains(entry))
            .Order(StringComparer.Ordinal)
            .ToList();

        stale.Should().BeEmpty(
            "an entry that no longer matches an undefined reference (the stylesheet changed, or MudBlazor now defines the name) would silently exempt the next misspelling of it; stale: {0}",
            string.Join("; ", stale));
    }

    private static HashSet<string> RenderPaletteVariables()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var isDarkMode in new[] { false, true })
        {
            using var context = new BunitContext();
            context.JSInterop.Mode = JSRuntimeMode.Loose;
            context.Services.AddMudServices();

            var provider = context.Render<MudThemeProvider>(parameters => parameters
                .Add(p => p.Theme, new MudTheme())
                .Add(p => p.IsDarkMode, isDarkMode));

            foreach (Match match in PaletteDeclarationPattern.Matches(provider.Markup))
            {
                names.Add(match.Groups["name"].Value);
            }
        }

        return names;
    }

    private static List<MudPaletteReference> UndefinedReferencesIn(
        string relativePath,
        string stylesheet,
        IReadOnlySet<string> definedVariables)
    {
        var css = StripComments(stylesheet);
        return [.. PaletteReferencePattern.Matches(css)
            .Where(match => !definedVariables.Contains(match.Groups["name"].Value))
            .Select(match => new MudPaletteReference(relativePath, LineOf(css, match.Index), match.Groups["name"].Value))];
    }

    private static IEnumerable<string> EnumerateStylesheets(string root)
    {
        if (!Directory.Exists(root))
        {
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory, "*.css").Order(StringComparer.Ordinal))
            {
                yield return file;
            }

            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (!IsSkipped(child))
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static bool IsSkipped(string directory)
    {
        var name = Path.GetFileName(directory);
        if (SkippedDirectoryNames.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        // Vendored client libraries (libman, npm copies) live under wwwroot/lib and are not the
        // application's own stylesheets.
        return string.Equals(name, "lib", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), "wwwroot", StringComparison.OrdinalIgnoreCase);
    }

    // Blanks every /* ... */ comment while keeping its line breaks, so the reported line numbers stay
    // those of the file.
    private static string StripComments(string css) =>
        CommentPattern.Replace(css, comment => BlankKeepingLineBreaks(comment.Value));

    private static string BlankKeepingLineBreaks(string text) =>
        string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = source[i] is '\r' or '\n' ? source[i] : ' ';
            }
        });

    private static int LineOf(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    [GeneratedRegex(@"var\(\s*(?<name>--mud-palette-[A-Za-z0-9-]+)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PaletteReferencePattern { get; }

    [GeneratedRegex(@"(?<name>--mud-palette-[A-Za-z0-9-]+)\s*:", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PaletteDeclarationPattern { get; }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CommentPattern { get; }
}
