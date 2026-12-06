using AwesomeAssertions;
using MMCA.Common.Testing.UI.Theming;
using Xunit.Sdk;

namespace MMCA.Common.UI.Tests.Testing.Theming;

/// <summary>
/// The palette-token gate's own behaviour, driven against throwaway stylesheet trees: the allowed set
/// comes from MudBlazor's rendered output (so <c>--mud-palette-background-gray</c> is in it and the
/// misspelled <c>-grey</c> is not), a <c>-grey</c> reference fails the gate and a <c>-gray</c> one
/// passes, comments and vendored <c>wwwroot/lib</c> trees are ignored, and a stale allow-list entry
/// fails.
/// </summary>
public sealed class MudPaletteVariableTestsBaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mmca-palette-").FullName;

    /// <summary>Removes the temp tree.</summary>
    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A handle still closing on a slow file system must not fail a test that already passed.
        }
    }

    [Fact]
    public void TheDefinedSet_ComesFromMudBlazor_AndHasGrayButNotGrey()
    {
        var defined = MudPaletteVariableTestsBase.MudBlazorPaletteVariables();

        defined.Should().Contain("--mud-palette-background-gray");
        defined.Should().Contain("--mud-palette-text-primary");
        defined.Should().Contain("--mud-palette-lines-default");
        defined.Should().Contain("--mud-palette-primary-text");
        defined.Should().Contain("--mud-palette-surface");
        defined.Should().Contain("--mud-palette-lines-inputs");
        defined.Should().Contain("--mud-palette-action-default-hover");
        defined.Should().NotContain("--mud-palette-background-grey", "MudBlazor spells the token gray");
    }

    [Fact]
    public void AGreyReference_IsFlaggedWithItsFileAndLine()
    {
        Write("Source/Pages/Home.razor.css", ".hero {\n    background: var(--mud-palette-background-grey);\n}\n");

        var scan = Scan();

        scan.StylesheetsScanned.Should().Be(1);
        scan.UndefinedReferences.Should().ContainSingle()
            .Which.ToString().Should().Be("Pages/Home.razor.css:2 --mud-palette-background-grey");
    }

    [Fact]
    public void AGrayReference_Passes()
    {
        Write("Source/Pages/Home.razor.css", ".hero { background: var(--mud-palette-background-gray); }\n");

        Scan().UndefinedReferences.Should().BeEmpty();
    }

    [Fact]
    public void TheGate_FailsOnGrey_AndPassesOnGray()
    {
        Write("Source/wwwroot/site.css", ".band { background: var(--mud-palette-background-grey); }\n");
        var failing = new Harness(_root, []);
        var act = failing.Stylesheets_ReferenceOnlyPaletteVariablesMudBlazorDefines;
        act.Should().Throw<XunitException>().WithMessage("*wwwroot/site.css:1 --mud-palette-background-grey*");

        Write("Source/wwwroot/site.css", ".band { background: var(--mud-palette-background-gray); }\n");
        new Harness(_root, []).Stylesheets_ReferenceOnlyPaletteVariablesMudBlazorDefines();
    }

    [Fact]
    public void CommentsAndVendoredLibraries_AreNotScanned()
    {
        Write("Source/App/app.css", "/* never var(--mud-palette-background-grey) here */\n.a { color: var(--mud-palette-text-primary); }\n");
        Write("Source/App/wwwroot/lib/vendor/vendor.css", ".b { color: var(--mud-palette-not-a-token); }\n");
        Write("Source/App/obj/Debug/App.styles.css", ".c { color: var(--mud-palette-not-a-token); }\n");

        var scan = Scan();

        scan.StylesheetsScanned.Should().Be(1, "only the application's own stylesheet is read");
        scan.UndefinedReferences.Should().BeEmpty();
    }

    [Fact]
    public void AnAllowListedName_IsExempt_AndAStaleEntryFails()
    {
        Write("Source/App/app.css", ".a { color: var(--mud-palette-brand-accent); }\n");

        new Harness(_root, ["--mud-palette-brand-accent"]).Stylesheets_ReferenceOnlyPaletteVariablesMudBlazorDefines();
        new Harness(_root, ["--mud-palette-brand-accent"]).AllowList_HasNoStaleEntries();

        var stale = new Harness(_root, ["--mud-palette-brand-accent", "--mud-palette-background-grey"]);
        var act = stale.AllowList_HasNoStaleEntries;
        act.Should().Throw<XunitException>().WithMessage("*stale: --mud-palette-background-grey*");
    }

    [Fact]
    public void AScanThatReachesTooFewStylesheets_Fails()
    {
        var empty = new Harness(_root, []);
        var act = empty.Stylesheets_ReferenceOnlyPaletteVariablesMudBlazorDefines;

        act.Should().Throw<XunitException>();
    }

    private MudPaletteScanResult Scan() =>
        MudPaletteVariableTestsBase.FindUndefinedPaletteReferences(
            [Path.Combine(_root, "Source")],
            MudPaletteVariableTestsBase.MudBlazorPaletteVariables());

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Points the base at a temp tree; it declares no tests of its own.</summary>
    private sealed class Harness(string root, IReadOnlyCollection<string> allowed) : MudPaletteVariableTestsBase
    {
        protected override string RepoRoot => root;

        protected override IReadOnlyCollection<string> AllowedUndefinedVariables => allowed;
    }
}
