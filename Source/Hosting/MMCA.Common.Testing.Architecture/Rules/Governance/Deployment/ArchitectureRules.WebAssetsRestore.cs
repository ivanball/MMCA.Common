using System.Text.RegularExpressions;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// Web-assets restore fitness function: every Blazor host or client project (SDK
    /// <c>Microsoft.NET.Sdk.Web</c> or <c>Microsoft.NET.Sdk.BlazorWebAssembly</c>) that holds
    /// <c>.razor</c> files and commits a <c>packages.lock.json</c> states
    /// <c>&lt;RequiresAspNetWebAssets&gt;true&lt;/RequiresAspNetWebAssets&gt;</c> in its project file.
    /// <para>
    /// <b>Why.</b> The SDK adds the implicit <c>Microsoft.AspNetCore.App.Internal.Assets</c> package only
    /// when the evaluated project has <c>.razor</c> Content (target <c>ResolveRequiredWebAssets</c> in
    /// <c>Microsoft.NET.Sdk.Web.ProjectSystem.targets</c>). A Dockerfile that restores from a layer
    /// holding only project and lock files evaluates without that Content, drops the package and fails
    /// <c>dotnet restore --locked-mode</c> with NU1004 against a lock file generated with the sources
    /// present. PR CI rarely builds images, so the failure surfaces only on the deploy run. Stating the
    /// property makes restore independent of which source files are present; it changes no lock file,
    /// because restore with the sources present already sets it.
    /// </para>
    /// <para>
    /// <b>Scope.</b> Project files under <c>Source/</c> and <c>Tests/</c>, skipping <c>bin</c> and
    /// <c>obj</c>. A project with no <c>.razor</c> file (an API
    /// host) or no lock file is out of scope, as is a Razor class library
    /// (<c>Microsoft.NET.Sdk.Razor</c>), which never receives the implicit package.
    /// </para>
    /// </summary>
    /// <param name="repoRoot">The repository root, typically from <see cref="ArchitectureMapBase.FindRepoRoot(string)"/>.</param>
    public static void LockedBlazorProjectsStateWebAssets(string repoRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);

        var offenders = new List<string>();

        foreach (var treeName in new[] { "Source", "Tests" })
        {
            var tree = Path.Combine(repoRoot, treeName);
            if (!Directory.Exists(tree))
            {
                continue;
            }

            foreach (var projectFile in Directory.EnumerateFiles(tree, "*.csproj", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(repoRoot, projectFile).Replace('\\', '/');
                if (IsBuildOutputPath(relative))
                {
                    continue;
                }

                var projectFolder = Path.GetDirectoryName(projectFile)!;
                var content = File.ReadAllText(projectFile);
                if (!BlazorSdkPattern.IsMatch(content)
                    || !File.Exists(Path.Combine(projectFolder, "packages.lock.json"))
                    || !HasRazorFile(repoRoot, projectFolder)
                    || WebAssetsStatedPattern.IsMatch(content))
                {
                    continue;
                }

                offenders.Add($"  - {relative}");
            }
        }

        offenders.Sort(StringComparer.Ordinal);

        ArchitectureAssert.NoViolations(offenders,
            "a Web or BlazorWebAssembly project with .razor files and a committed packages.lock.json states "
                + "<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>, or a Docker restore from project and "
                + "lock files alone fails NU1004 on Microsoft.AspNetCore.App.Internal.Assets");
    }

    /// <summary>True when any <c>.razor</c> file sits under the project folder outside build output.</summary>
    private static bool HasRazorFile(string repoRoot, string projectFolder) =>
        Directory.EnumerateFiles(projectFolder, "*.razor", SearchOption.AllDirectories)
            .Any(file => !IsBuildOutputPath(Path.GetRelativePath(repoRoot, file).Replace('\\', '/')));

    [GeneratedRegex("""Sdk\s*=\s*"Microsoft\.NET\.Sdk\.(?:Web|BlazorWebAssembly)(?:/[^"]*)?"|<Sdk\s+Name\s*=\s*"Microsoft\.NET\.Sdk\.(?:Web|BlazorWebAssembly)[/"]""", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BlazorSdkPattern { get; }

    [GeneratedRegex("""<RequiresAspNetWebAssets>\s*true\s*</RequiresAspNetWebAssets>""", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WebAssetsStatedPattern { get; }
}
