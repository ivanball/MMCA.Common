using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Cqrs.RawQueryable;

/// <summary>
/// Self-test for the <see cref="RawQueryableConventionTestsBase"/> allowlist. Each fact points the
/// scan at a throwaway source tree and pins: an allowlisted file (keyed by its path relative to the
/// repo root) that still uses a raw queryable surface is exempt, an unlisted one is flagged, a file
/// that only shares the allowlisted file's name is flagged, and an entry that names no scanned file,
/// or a file with no raw queryable use left, is reported as stale. The probe subclass is private so xUnit does
/// not collect its inherited fact as a test of its own.
/// </summary>
public sealed class RawQueryableAllowlistTests
{
    private const string RawUse = "var rows = repository.TableNoTracking.Where(x => x.Id == id);";
    private const string CleanUse = "var rows = await repository.GetAllAsync(cancellationToken);";

    [Fact]
    public void AllowlistedFileWithRawUse_IsExempt()
    {
        using var repo = new TempRepo()
            .Write("App/AllowedHandler.cs", RawUse)
            .Write("App/CleanHandler.cs", CleanUse);

        var act = new ScanProbe(repo.Root, ["App/AllowedHandler.cs"]).ApplicationLayer_DoesNotUseRawQueryableSurfaces;

        act.Should().NotThrow("the allowlisted file still needs its exemption and no other file uses a raw surface");
    }

    [Fact]
    public void UnlistedFileWithRawUse_IsFlagged()
    {
        using var repo = new TempRepo().Write("App/NewHandler.cs", RawUse);

        var act = new ScanProbe(repo.Root, []).ApplicationLayer_DoesNotUseRawQueryableSurfaces;

        act.Should().Throw<XunitException>()
            .Which.Message.Should().Contain("App/NewHandler.cs:1", "a raw queryable use outside the allowlist is the violation the rule exists for");
    }

    [Fact]
    public void SameNamedFileInAnotherFolder_IsNotExempt()
    {
        using var repo = new TempRepo()
            .Write("App/Orders/ListHandler.cs", RawUse)
            .Write("App/Invoices/ListHandler.cs", RawUse);

        var act = new ScanProbe(repo.Root, ["App/Orders/ListHandler.cs"]).ApplicationLayer_DoesNotUseRawQueryableSurfaces;

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain("App/Invoices/ListHandler.cs:1", "an entry exempts one path, never every file that shares its name");
        message.Should().NotContain("App/Orders/ListHandler.cs:1", "the allowlisted path itself stays exempt");
    }

    [Fact]
    public void BareFileNameEntry_IsFlaggedAsStale()
    {
        using var repo = new TempRepo().Write("App/AllowedHandler.cs", RawUse);

        var act = new ScanProbe(repo.Root, ["AllowedHandler.cs"]).ApplicationLayer_DoesNotUseRawQueryableSurfaces;

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain(
            "AllowedHandler.cs is in AllowedFiles but names no scanned file that uses a raw IQueryable surface",
            "a file-name entry no longer matches anything, so a list that was not migrated to paths fails loudly");
        message.Should().Contain("App/AllowedHandler.cs:1", "and the file it meant to exempt is reported");
    }

    [Fact]
    public void AllowlistEntryNamingNoFile_IsFlaggedAsStale()
    {
        using var repo = new TempRepo().Write("App/CleanHandler.cs", CleanUse);

        var act = new ScanProbe(repo.Root, ["App/GhostHandler.cs"]).ApplicationLayer_DoesNotUseRawQueryableSurfaces;

        act.Should().Throw<XunitException>()
            .Which.Message.Should().Contain(
                "App/GhostHandler.cs is in AllowedFiles but names no scanned file that uses a raw IQueryable surface",
                "an entry for a file that no longer exists is stale and must be removed");
    }

    [Fact]
    public void AllowlistEntryForAFileWithNoRawUse_IsFlaggedAsStale()
    {
        using var repo = new TempRepo().Write("App/CleanHandler.cs", CleanUse);

        var act = new ScanProbe(repo.Root, ["App/CleanHandler.cs"]).ApplicationLayer_DoesNotUseRawQueryableSurfaces;

        act.Should().Throw<XunitException>()
            .Which.Message.Should().Contain(
                "App/CleanHandler.cs is in AllowedFiles but names no scanned file that uses a raw IQueryable surface",
                "an entry for a file that has been cleaned would let a raw use come back unnoticed");
    }

    /// <summary>Scans one temp folder, as the repo root, with a given allowlist.</summary>
    private sealed class ScanProbe(string root, IReadOnlyList<string> allowedFiles) : RawQueryableConventionTestsBase
    {
        protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

        protected override IReadOnlyList<string> AllowedFiles => allowedFiles;

        protected override string RepoRoot => root;

        protected override IEnumerable<string> ApplicationSourceDirectories()
        {
            yield return root;
        }
    }
}
