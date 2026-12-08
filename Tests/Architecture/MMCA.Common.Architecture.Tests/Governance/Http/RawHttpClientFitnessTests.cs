using System.Globalization;
using System.Text.RegularExpressions;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Http;

/// <summary>
/// Packaged framework code gets its <see cref="HttpClient"/> from <c>IHttpClientFactory</c> (a typed or
/// named client), so handler lifetime, DNS refresh, socket reuse and the shared delegating handlers stay
/// the factory's job. A raw construction compiles and works on a developer machine, then exhausts sockets
/// or pins a stale DNS answer under load, and no analyzer flags it. This gate scans <c>Source/**/*.cs</c>
/// and <c>Source/**/*.razor</c> as text and fails on <c>new HttpClient(</c>, <c>new HttpClient {</c>
/// (an object initializer with no argument list, across a line break too) and a target-typed
/// <c>new(</c> assigned to an <see cref="HttpClient"/> field, property or variable, outside the
/// reviewed allow-list below.
/// <para>
/// The <c>MMCA.Common.Testing*</c> packages are out of scope: they are test infrastructure, run inside a
/// test process that owns its own clients and probes, and never ship into a consumer's production host.
/// </para>
/// <para>
/// The allow-list is exact at file granularity, keyed by path (never by line number, so an unrelated edit
/// in a listed file does not break it). A listed file that no longer constructs a raw client fails too,
/// so the list only shrinks.
/// </para>
/// </summary>
public sealed partial class RawHttpClientFitnessTests
{
    private const string Remedy =
        "resolve the client from IHttpClientFactory (AddHttpClient / a typed client); if the site truly cannot, "
        + "add it to AllowedFiles with the reason the factory is unavailable there";

    /// <summary>
    /// Files under <c>Source/</c> (forward slashes) that may construct a raw <see cref="HttpClient"/>,
    /// each with the reason the factory is not available or not appropriate there.
    /// </summary>
    private static readonly Dictionary<string, string> AllowedFiles = new(StringComparer.Ordinal)
    {
        ["Core/MMCA.Common.Infrastructure/Persistence/DbContexts/CosmosDbContext.cs"] =
            "the Cosmos SDK's own HttpClientFactory delegate, set while the context configures itself (no "
            + "service provider in reach): it hands the SDK a client whose handler accepts the self-signed "
            + "certificate, only for the emulator key on a loopback endpoint; the SDK owns that client",
        ["Hosting/MMCA.Common.Aspire/Warmup/SelfHttpWarmupTaskBase.cs"] =
            "a one-shot replay of hot read paths against this host's own loopback Kestrel endpoint, with the "
            + "request version the derived task picks, disposed with its private SocketsHttpHandler when the "
            + "warm-up ends; a factory client would keep a pooled handler alive for a job that runs once",
        ["Hosting/MMCA.Common.Aws/AwsTelemetryExporterExtensions.cs"] =
            "OtlpExporterOptions.HttpClientFactory is the OpenTelemetry exporter's own client-creation "
            + "delegate, called and owned by the exporter; it is where the SigV4 signing handler goes in "
            + "front of every export request",
        ["Hosting/MMCA.Common.Gcp/GoogleCloudTelemetryExporterExtensions.cs"] =
            "OtlpExporterOptions.HttpClientFactory is the OpenTelemetry exporter's own client-creation "
            + "delegate, called and owned by the exporter; it is where the Google access-token handler goes "
            + "in front of every export request",
        ["Hosting/MMCA.Common.Aspire.Hosting/H2cEndpointHealthCheck.cs"] =
            "the AppHost's process-wide static h2c prober for Aspire resources, outside any app DI container; "
            + "its static SocketsHttpHandler keeps HTTP/2 keep-alive pings on, and the pings are what tear "
            + "down a connection accepted but never answered (the 2026-08-31 apphost-smoke wedge)",
        ["Presentation/MMCA.Common.UI/Common/Settings/MmcaClientConfigBootstrap.cs"] =
            "loads the WASM client configuration in Program.cs before the host and its DI container exist, "
            + "so there is no IHttpClientFactory yet; the client is used for one bounded fetch and disposed",
    };

    [Fact]
    public void RawHttpClient_IsConstructedOnlyAtReviewedSites()
    {
        var violations = ScanSource()
            .Where(hit => !AllowedFiles.ContainsKey(hit.File))
            .Select(hit => $"  - Source/{hit.File}:{hit.Line.ToString(CultureInfo.InvariantCulture)}: {hit.Text}");

        ArchitectureAssert.NoViolations(violations, $"a raw HttpClient is constructed outside the allow-list; {Remedy}");
    }

    [Fact]
    public void AllowList_HasNoStaleEntries()
    {
        var filesWithHits = ScanSource().Select(hit => hit.File).ToHashSet(StringComparer.Ordinal);

        var stale = AllowedFiles.Keys
            .Where(file => !filesWithHits.Contains(file))
            .Select(file => $"  - Source/{file}");

        ArchitectureAssert.NoViolations(
            stale,
            "an allow-listed file no longer constructs a raw HttpClient (or no longer exists); remove its entry so a later regression there is caught");
    }

    [Fact]
    public void AllowList_EveryEntryCarriesAReason()
    {
        var unexplained = AllowedFiles
            .Where(entry => string.IsNullOrWhiteSpace(entry.Value))
            .Select(entry => $"  - Source/{entry.Key}");

        ArchitectureAssert.NoViolations(unexplained, "every allow-listed raw HttpClient site states why the factory is not used there");
    }

    [Fact]
    public void AllowList_NamesNoTestingPackage() =>
        AllowedFiles.Keys.Where(IsTestingPackage).Should().BeEmpty(
            "the Testing packages are out of scope, so an entry for one could never be reached and would only look like coverage");

    [Theory]
    [InlineData("var c = new HttpClient();")]
    [InlineData("return new HttpClient(handler);")]
    [InlineData("using var client = new HttpClient\r\n        {\r\n            BaseAddress = baseAddress,")]
    [InlineData("var c = new System.Net.Http.HttpClient(handler);")]
    [InlineData("var c = new global::System.Net.Http.HttpClient();")]
    [InlineData("options.HttpClientFactory = () => new HttpClient(\n    handler)")]
    [InlineData("private static readonly HttpClient ProbeClient =\r\n        new(ProbeHandler, disposeHandler: false);")]
    [InlineData("HttpClient client = new();")]
    [InlineData("HttpClient? client = new() { Timeout = timeout };")]
    [InlineData("public HttpClient Client { get; } = new();")]
    public void Detector_Flags_RawConstruction(string code) =>
        RawHttpClient.IsMatch(code).Should().BeTrue("the code constructs a raw HttpClient");

    [Theory]
    [InlineData("using var handler = new HttpClientHandler();")]
    [InlineData("var handler = new SocketsHttpHandler();")]
    [InlineData("var client = httpClientFactory.CreateClient(\"api\");")]
    [InlineData("HttpClient client = factory.CreateClient();")]
    [InlineData("IHttpClientFactory factory = new TestFactory();")]
    [InlineData("services.AddHttpClient<ApiClient>(client => client.Timeout = timeout);")]
    [InlineData("private readonly HttpClient _client;")]
    public void Detector_Accepts_FactoryAndNonClientCode(string code) =>
        RawHttpClient.IsMatch(code).Should().BeFalse("the code constructs no raw HttpClient");

    [Theory]
    [InlineData("Hosting/MMCA.Common.Testing/Fixtures/Probe.cs", true)]
    [InlineData("Hosting/MMCA.Common.Testing.Aspire/Probes/H2cProbe.cs", true)]
    [InlineData("Hosting/MMCA.Common.Testing.E2E/Browser.cs", true)]
    [InlineData("Hosting/MMCA.Common.Aspire.Hosting/H2cEndpointHealthCheck.cs", false)]
    [InlineData("Hosting/MMCA.Common.AI.Testing/Recorder.cs", false)]
    [InlineData("Core/MMCA.Common.Infrastructure/TestingHelpers.cs", false)]
    public void Scope_ExcludesExactlyTheTestingPackages(string relativePath, bool excluded) =>
        IsTestingPackage(relativePath).Should().Be(excluded);

    private static List<RawClientHit> ScanSource()
    {
        var sourceRoot = Path.Combine(ArchitectureMapBase.FindRepoRoot("MMCA.Common.slnx"), "Source");
        var files = Directory
            .EnumerateFiles(sourceRoot, "*.*", SearchOption.AllDirectories)
            .Where(p => (p.EndsWith(".cs", StringComparison.Ordinal) || p.EndsWith(".razor", StringComparison.Ordinal))
                && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(p => (Full: p, Relative: Path.GetRelativePath(sourceRoot, p).Replace(Path.DirectorySeparatorChar, '/')))
            .Where(f => !IsTestingPackage(f.Relative))
            .OrderBy(f => f.Relative, StringComparer.Ordinal)
            .ToList();

        // Non-vacuous floor: a wrong scan root must not let the gate pass having read nothing.
        files.Should().HaveCountGreaterThan(500, "the scan must cover the framework's Source tree");

        var hits = new List<RawClientHit>();
        foreach (var (full, relative) in files)
        {
            var text = File.ReadAllText(full);
            foreach (Match match in RawHttpClient.Matches(text))
            {
                // Report the whole source line the match starts on, not just the matched fragment.
                var lineStart = text.AsSpan(0, match.Index).LastIndexOf('\n') + 1;
                var lineLength = text.AsSpan(match.Index).IndexOf('\n');
                var lineEnd = lineLength < 0 ? text.Length : match.Index + lineLength;
                var sourceLine = text[lineStart..lineEnd].Trim();
                var line = 1 + text.AsSpan(0, match.Index).Count('\n');
                hits.Add(new RawClientHit(relative, line, sourceLine));
            }
        }

        return hits;
    }

    /// <summary>
    /// True for a path inside a <c>MMCA.Common.Testing</c> or <c>MMCA.Common.Testing.*</c> project folder.
    /// <c>MMCA.Common.AI.Testing</c> is not one of them and stays in scope.
    /// </summary>
    private static bool IsTestingPackage(string relativePath) =>
        relativePath.Split('/').Any(segment =>
            string.Equals(segment, "MMCA.Common.Testing", StringComparison.Ordinal)
            || segment.StartsWith("MMCA.Common.Testing.", StringComparison.Ordinal));

    /// <summary>
    /// <c>new HttpClient(</c> or <c>new HttpClient {</c> (optionally namespace-qualified, whitespace and
    /// line breaks allowed before the bracket), or a target-typed <c>new(</c> assigned to a declaration
    /// typed <see cref="HttpClient"/> (field, local or auto-property initializer).
    /// </summary>
    [GeneratedRegex(
        @"\bnew\s+(global::)?(System\.Net\.Http\.)?HttpClient\s*[({]"
        + @"|\bHttpClient\??\s+\w+\s*(\{[^{}]*\}\s*)?=\s*new\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RawHttpClient { get; }

    /// <summary>One raw construction: the file under <c>Source/</c>, its 1-based line, and the line's text.</summary>
    private sealed record RawClientHit(string File, int Line, string Text);
}
