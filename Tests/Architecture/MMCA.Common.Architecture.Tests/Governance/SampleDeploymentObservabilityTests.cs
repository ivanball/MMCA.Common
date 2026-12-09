using System.Text.Json;
using System.Text.RegularExpressions;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance;

/// <summary>
/// Runs the shipped alert-to-runbook pairing gate (rubric section 13) over the framework's own
/// deployment sample, <c>samples/deployment</c>. The sample is the artifact consumers copy, so a
/// runbook section that went missing there propagates into every repository that lifted it; this is
/// the gate proving its own worked example, which is also the only place in this repository where
/// the base runs against real infrastructure rather than a fixture.
/// <para>
/// It also pins the security posture of the sample and of the release pipeline: Entra-only SQL with no
/// allow-all rule, a purge-protected default-deny Key Vault, audit diagnostics and the sign-in alert,
/// and the release workflow's per-job permissions, publish jobs that run no repository code, pinned
/// actions, provenance and the attached SBOM, and the controls in front of the irreversible publish:
/// the <c>release</c> environment on both publish jobs, which need both pack jobs, the
/// vMAJOR.MINOR.PATCH tag gate and the merged-main ancestry check. Those are the properties a
/// contributor could otherwise remove with every other gate staying green.
/// </para>
/// </summary>
public sealed partial class SampleDeploymentObservabilityTests : ObservabilityConventionTestsBase
{
    private const string ReleaseWorkflowResource = "workflows.release.yml";
    private const string CiWorkflowResource = "workflows.ci.yml";
    private const string LoadTestsWorkflowResource = "workflows.load-tests.yml";

    // The one accepted release tag shape, exactly as the bash gate spells it.
    private const string TagGate = """[[ "$TAG" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]]""";

    // The release jobs that hold the nuget.org OIDC identity. Everything else runs without it.
    private static readonly string[] PublishJobs = ["publish", "publish-maui"];

    // The release jobs that build, test and pack; every publish job needs both.
    private static readonly string[] PackJobs = ["pack", "pack-maui"];

    protected override string BicepResource => "samples.deployment.main.bicep";

    protected override string RunbookResource => "samples.deployment.OPERATIONS.md";

    // The sample provisions failed-requests, server-response-time, availability, ai-token-spend,
    // signin-failures and broker-faults. Raise this with the sample, never to make a red run go green.
    protected override int MinimumAlertSpecs => 6;

    // The sample is the deployment consumers copy, so it must also ship the operator-facing view the
    // alerts point at (rubric section 13): a workbook or portal dashboard resource in main.bicep.
    protected override bool RequireWorkbook => true;

    [Fact]
    public void SampleSqlServer_IsEntraOnly_WithNoAllowAllAzureRule()
    {
        var bicep = Read(BicepResource);

        bicep.Should().Contain("azureADOnlyAuthentication: true", because: "the sample SQL server must accept Entra sign-ins only, so there is no SQL login or password to leak");
        AllowAllFirewallRuleRegex.IsMatch(bicep).Should().BeFalse(because: "a 0.0.0.0 firewall rule admits connection attempts from every Azure-hosted machine in every tenant");
        bicep.Should().NotContain("AllowAllWindowsAzureIps", because: "the allow-all-Azure rule must not come back under its portal name either");
    }

    [Fact]
    public void SampleKeyVault_IsPurgeProtected_AndDefaultDeny()
    {
        var vault = ResourceBlock(Read(BicepResource), "Microsoft.KeyVault/vaults");

        vault.Should().Contain("enablePurgeProtection: true", because: "a deleted vault and its secrets must stay recoverable for the whole retention window");
        vault.Should().Contain("defaultAction: 'Deny'", because: "the vault data plane must be unreachable until a network rule admits the app");
        vault.Should().Contain("bypass: 'AzureServices'", because: "only trusted Azure services bypass the vault network ACL");
    }

    [Fact]
    public void SampleDeployment_SendsKeyVaultAndSqlAuditToTheWorkspace()
    {
        var bicep = Read(BicepResource);
        var diagnostics = ResourceBlocks(bicep, "Microsoft.Insights/diagnosticSettings");

        diagnostics.Should().Contain(
            block => block.Contains("scope: keyVault", StringComparison.Ordinal) && block.Contains("category: 'AuditEvent'", StringComparison.Ordinal),
            because: "every Key Vault secret read and write must be recorded in the workspace, outside the vault");
        diagnostics.Should().Contain(
            block => block.Contains("category: 'SQLSecurityAuditEvents'", StringComparison.Ordinal),
            because: "SQL server sign-ins must be recorded in the workspace, outside the database");
        ResourceBlock(bicep, "Microsoft.Sql/servers/auditingSettings").Should().Contain(
            "isAzureMonitorTargetEnabled: true",
            because: "SQL auditing must be switched on and routed to the diagnostic setting, or the setting stays empty");
    }

    [Fact]
    public void SampleDeployment_AlertsOnFailedSignIns_AndDocumentsTheSecuritySignals()
    {
        var bicep = Read(BicepResource);
        var specs = bicep[bicep.IndexOf("var sloAlertSpecs", StringComparison.Ordinal)..bicep.IndexOf("resource sloAlerts", StringComparison.Ordinal)];

        specs.Should().Contain("key: 'signin-failures'", because: "the sample must page on failed password sign-ins");
        specs.Should().Contain("mmca.auth.signin", because: "the sign-in alert reads the framework's unsampled sign-in counter");
        Read(RunbookResource).Should().Contain("\n## Security signals", because: "OPERATIONS.md must tell the operator where the security records are and what to do on a suspected credential exposure");
    }

    [Fact]
    public void SampleDeployment_AlertsOnDeadLetteredIntegrationEvents()
    {
        var bicep = Read(BicepResource);
        var specs = bicep[bicep.IndexOf("var sloAlertSpecs", StringComparison.Ordinal)..bicep.IndexOf("resource sloAlerts", StringComparison.Ordinal)];

        specs.Should().Contain("key: 'broker-faults'", because: "the sample must page when integration events are dead-lettered");
        specs.Should().Contain("Name == \"broker.fault.count\"", because: "the broker alert reads the framework's dead-letter counter on the MMCA.Common.Broker meter");
        specs.Should().Contain("threshold: brokerFaultAlertThreshold", because: "the ceiling is a deployment parameter, like the AI-token and sign-in ceilings");
    }

    [Fact]
    public void ReleaseWorkflow_DeclaresPermissionsOnEveryJob_AndTheOidcTokenOnlyOnPublishJobs()
    {
        var jobs = Jobs(Read(ReleaseWorkflowResource));

        jobs.Should().ContainKeys(PublishJobs);
        foreach (var (name, body) in jobs)
        {
            body.Should().MatchRegex("(?m)^    permissions:", because: $"release job '{name}' must state its own token permissions rather than inherit the repository default");

            var isPublish = PublishJobs.Contains(name, StringComparer.Ordinal);
            IdTokenWriteRegex.IsMatch(body).Should().Be(isPublish, because: $"only the publish jobs may mint the nuget.org OIDC token (job '{name}')");
            AttestationsWriteRegex.IsMatch(body).Should().Be(isPublish, because: $"only the publish jobs may write attestations (job '{name}')");
        }
    }

    [Fact]
    public void ReleaseWorkflow_PublishJobsRunNoRepositoryCode()
    {
        var jobs = Jobs(Read(ReleaseWorkflowResource));

        foreach (var name in PublishJobs)
        {
            var body = jobs[name];

            body.Should().NotContain("actions/checkout", because: $"'{name}' holds the publishing identity, so it must not check out repository code");
            body.Should().NotContain("./.github/actions/", because: $"'{name}' must not run a repository composite action");
            RepositoryCodeCommandRegex.IsMatch(body).Should().BeFalse(because: $"'{name}' must not restore, build, test or pack: those run unprivileged in the pack jobs");
            body.Should().Contain("actions/attest-build-provenance@", because: $"'{name}' must attest what it pushes");
            body.Should().MatchRegex(@"\*\.nupkg", because: $"'{name}' must attest the packages");
            body.Should().MatchRegex(@"\.cdx\.json", because: $"'{name}' must attest the SBOM it hands to the release");
        }
    }

    [Fact]
    public void ReleaseWorkflow_RestoresLocked_AndAttachesTheSbomsToTheRelease()
    {
        var jobs = Jobs(Read(ReleaseWorkflowResource));

        foreach (var name in new[] { "pack", "pack-maui" })
        {
            jobs[name].Should().MatchRegex(@"dotnet restore [^\r\n]*--locked-mode", because: $"'{name}' must build the release from the committed lock graph");
        }

        jobs["github-release"].Should().MatchRegex(@"gh release create [^\r\n]*\$\{sboms\[@\]\}", because: "the CycloneDX SBOMs must be attached to the GitHub release, not left to expire as workflow artifacts");
    }

    // STRIDE-T-002: the publish jobs hold the nuget.org OIDC identity, so they install the exact SDK
    // global.json pins rather than whatever 11.0.x resolves to on the day of the release.
    [Fact]
    public void ReleaseWorkflow_PublishJobsInstallTheExactSdkGlobalJsonPins()
    {
        var jobs = Jobs(Read(ReleaseWorkflowResource));
        using var globalJson = JsonDocument.Parse(Read("global.json"));
        var pinned = globalJson.RootElement.GetProperty("sdk").GetProperty("version").GetString();

        foreach (var name in PublishJobs)
        {
            var versions = DotnetVersionRegex.Matches(jobs[name]).Select(match => match.Groups["version"].Value).ToList();

            versions.Should().NotBeEmpty(because: $"'{name}' installs the SDK that runs dotnet nuget push");
            versions.Should().AllBe(pinned!, because: $"'{name}' must install exactly the SDK global.json pins, never a floating band");
        }
    }

    [Fact]
    public void ReleaseWorkflow_PublishJobsWaitOnTheReleaseEnvironment_AndNeedBothPackJobs()
    {
        var jobs = Jobs(Read(ReleaseWorkflowResource));

        foreach (var name in PublishJobs)
        {
            ReleaseEnvironmentRegex.IsMatch(jobs[name]).Should().BeTrue(
                because: $"'{name}' pushes to nuget.org, where a version can never be withdrawn, so it must wait on the release environment's protection rules");
            NeedsOf(jobs[name]).Should().BeEquivalentTo(
                PackJobs,
                because: $"'{name}' must not push any package of the lockstep set until every gate of both pack jobs has passed");
        }
    }

    [Fact]
    public void ReleaseWorkflow_GatesTheTagShapeBeforeAnythingElse()
    {
        var jobs = Jobs(Read(ReleaseWorkflowResource));

        foreach (var name in PackJobs)
        {
            var body = jobs[name];
            var gate = body.IndexOf(TagGate, StringComparison.Ordinal);

            gate.Should().BeGreaterThanOrEqualTo(0, because: $"'{name}' must refuse any tag that is not exactly vMAJOR.MINOR.PATCH");
            gate.Should().BeLessThan(
                body.IndexOf("actions/checkout", StringComparison.Ordinal),
                because: $"'{name}' must validate the tag before it checks out or runs anything");
        }

        jobs["github-release"].Should().Contain(TagGate, because: "the release job re-validates the tag it names the release after");
    }

    [Fact]
    public void ReleaseWorkflow_PackJobsRefuseATagNotOnMergedMain()
    {
        var jobs = Jobs(Read(ReleaseWorkflowResource));

        foreach (var name in PackJobs)
        {
            var body = jobs[name];

            body.Should().MatchRegex(@"(?m)^\s*fetch-depth:\s*0\b", because: $"'{name}' needs full history to prove the tagged commit is reachable from main");
            body.Should().Contain(
                "git fetch --no-tags origin +refs/heads/main:refs/remotes/origin/main",
                because: $"'{name}' must compare against the real main tip");
            body.Should().Contain(
                """git merge-base --is-ancestor "$GITHUB_SHA" refs/remotes/origin/main""",
                because: $"a tag is pushed outside the PR flow, so '{name}' must refuse a commit that did not land on main through a PR");
        }
    }

    [Theory]
    [InlineData(ReleaseWorkflowResource)]
    [InlineData(CiWorkflowResource)]
    [InlineData(LoadTestsWorkflowResource)]
    public void Workflow_PinsEveryActionToACommitSha(string workflowResource)
    {
        var unpinned = UsesRegex.Matches(Read(workflowResource))
            .Select(m => m.Groups["ref"].Value)
            .Where(reference => !reference.StartsWith("./", StringComparison.Ordinal) && !PinnedActionRegex.IsMatch(reference))
            .ToList();

        unpinned.Should().BeEmpty(because: "a third-party action must be pinned to a full commit SHA, so a moved tag cannot change what runs");
    }

    [Theory]
    [InlineData(ReleaseWorkflowResource)]
    [InlineData(CiWorkflowResource)]
    public void Workflow_PinsTheMauiWorkloadVersion(string workflowResource)
    {
        var workflow = Read(workflowResource);

        MauiWorkloadEnvRegex.IsMatch(workflow).Should().BeTrue(because: "the MAUI workload set version is declared once, as a workflow env value");
        WorkloadInstallRegex.Matches(workflow).Should().NotBeEmpty().And.AllSatisfy(
            m => m.Value.Should().Contain("--version \"$env:MAUI_WORKLOAD_VERSION\"", because: "every MAUI workload install must use the pinned workload set"));
    }

    /// <summary>
    /// The jobs of a workflow, keyed by job id, each body with its full-line comments removed so that
    /// prose about a permission never counts as the permission.
    /// </summary>
    private static Dictionary<string, string> Jobs(string workflow)
    {
        var lines = workflow.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var start = lines.IndexOf("jobs:");
        start.Should().BeGreaterThanOrEqualTo(0, because: "the workflow must declare a jobs: section");

        var jobs = new Dictionary<string, string>(StringComparer.Ordinal);
        string? current = null;
        var body = new List<string>();
        foreach (var line in lines.Skip(start + 1))
        {
            var header = JobHeaderRegex.Match(line);
            if (header.Success)
            {
                if (current is not null)
                {
                    jobs[current] = string.Join('\n', body);
                }

                current = header.Groups["job"].Value;
                body.Clear();
                continue;
            }

            if (current is not null && line.TrimStart() is not ['#', ..])
            {
                body.Add(line);
            }
        }

        if (current is not null)
        {
            jobs[current] = string.Join('\n', body);
        }

        return jobs;
    }

    /// <summary>The job ids one job body names under <c>needs:</c>, in either the list or the single-id form.</summary>
    private static List<string> NeedsOf(string jobBody)
    {
        var needs = NeedsRegex.Match(jobBody);
        needs.Success.Should().BeTrue(because: "the job must declare what it needs");

        return [.. needs.Groups["list"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    /// <summary>Every top-level bicep resource of the given type, from its declaration to its closing brace.</summary>
    private static List<string> ResourceBlocks(string bicep, string resourceType)
    {
        var blocks = new List<string>();
        var marker = $"'{resourceType}@";
        var lines = bicep.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("resource ", StringComparison.Ordinal) || !lines[i].Contains(marker, StringComparison.Ordinal))
            {
                continue;
            }

            var end = lines.FindIndex(i, l => l == "}");
            end.Should().BeGreaterThan(i, because: $"the {resourceType} resource must close with a top-level brace");
            blocks.Add(string.Join('\n', lines.GetRange(i, end - i + 1)));
        }

        return blocks;
    }

    private static string ResourceBlock(string bicep, string resourceType)
    {
        var blocks = ResourceBlocks(bicep, resourceType);
        blocks.Should().ContainSingle(because: $"the sample declares exactly one {resourceType} resource");
        return blocks[0];
    }

    private string Read(string logicalName)
    {
        using var stream = ResourceAssembly.GetManifestResourceStream(logicalName);
        stream.Should().NotBeNull(because: $"{logicalName} must be embedded as a resource in {ResourceAssembly.GetName().Name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"startIpAddress:\s*'0\.0\.0\.0'", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AllowAllFirewallRuleRegex { get; }

    [GeneratedRegex(@"^  (?<job>[A-Za-z0-9_-]+):\s*$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex JobHeaderRegex { get; }

    [GeneratedRegex(@"(?m)^    environment:\s*release\s*$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ReleaseEnvironmentRegex { get; }

    [GeneratedRegex(@"(?m)^    needs:\s*(\[(?<list>[^\]]*)\]|(?<list>[A-Za-z0-9_-]+))\s*$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex NeedsRegex { get; }

    [GeneratedRegex(@"(?m)^\s*id-token:\s*write\b", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex IdTokenWriteRegex { get; }

    [GeneratedRegex(@"(?m)^\s*attestations:\s*write\b", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AttestationsWriteRegex { get; }

    [GeneratedRegex(@"(?m)^\s*dotnet-version:\s*(?<version>[^\s#]+)\s*$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DotnetVersionRegex { get; }

    [GeneratedRegex(@"\bdotnet\s+(restore|build|test|pack)\b", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex RepositoryCodeCommandRegex { get; }

    [GeneratedRegex(@"(?m)^\s*(-\s+)?uses:\s*(?<ref>[^\s#]+)", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex UsesRegex { get; }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+@[0-9a-f]{40}$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PinnedActionRegex { get; }

    [GeneratedRegex(@"(?m)^  MAUI_WORKLOAD_VERSION:\s*'\d+\.\d+\.\d+(\.\d+)?'", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MauiWorkloadEnvRegex { get; }

    [GeneratedRegex(@"dotnet workload install maui[^\r\n]*", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex WorkloadInstallRegex { get; }
}
