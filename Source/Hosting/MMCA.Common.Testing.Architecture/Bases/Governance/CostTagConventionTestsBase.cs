using System.Text.RegularExpressions;

namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// FinOps attribution gate (rubric section 31, cost visibility): every container app the consumer's
/// <c>infra/main.bicep</c> declares must carry a per-service <c>service</c> tag on top of the shared
/// <c>commonTags</c>, and every per-service database must carry the same dimension, so Azure Cost
/// Analysis can split the bill by service instead of stopping at the application total. A new app
/// added with plain <c>tags: commonTags</c> would silently fold its spend into an unattributed bucket,
/// with nothing else failing. A minimum container-app floor keeps the gate non-vacuous, so a drifted
/// parse anchor fails loudly instead of passing with zero discovered apps.
/// <para>
/// <b>Subclassing:</b> embed the template as a manifest resource in the SUBCLASS's test project with
/// the logical name <c>infra.main.bicep</c> (the same resource
/// <see cref="ObservabilityConventionTestsBase"/> reads), then supply
/// <see cref="MinimumContainerApps"/> and <see cref="DatabaseNamePrefix"/>:
/// </para>
/// <code>
/// &lt;EmbeddedResource Include="..\..\..\infra\main.bicep"&gt;
///   &lt;LogicalName&gt;infra.main.bicep&lt;/LogicalName&gt;
/// &lt;/EmbeddedResource&gt;
/// </code>
/// <para>
/// Resources are read from <see cref="ResourceAssembly"/>, which defaults to the DERIVED type's
/// assembly, so the base finds the consumer's template rather than looking inside this package.
/// </para>
/// </summary>
public abstract partial class CostTagConventionTestsBase
{
    /// <summary>
    /// Lowest number of <c>Microsoft.App/containerApps</c> resources the template is expected to
    /// declare (for example every service plus the gateway and the UI host). Discovering fewer means
    /// the parse anchor drifted, not that the apps disappeared.
    /// </summary>
    protected abstract int MinimumContainerApps { get; }

    /// <summary>
    /// The prefix the template strips from each database name to derive its <c>service</c> tag value
    /// (for example <c>ADC_</c> for <c>ADC_Conference</c>).
    /// </summary>
    protected abstract string DatabaseNamePrefix { get; }

    /// <summary>Manifest-resource logical name of the consumer's IaC template.</summary>
    protected virtual string BicepResource => "infra.main.bicep";

    /// <summary>
    /// Assembly the embedded template is read from. Defaults to the derived type's assembly, so a
    /// subclass gets its OWN test project's resource with no extra wiring.
    /// </summary>
    protected virtual Assembly ResourceAssembly => GetType().Assembly;

    /// <summary>
    /// Every container app declares a <c>tags:</c> line containing a <c>service:</c> key (by convention
    /// a union of the shared tags with that key), within the first lines of its resource body. The
    /// check looks for the key on that line only, not for the union shape.
    /// </summary>
    [Fact]
    public void EveryContainerApp_CarriesAServiceTag()
    {
        var bicep = ReadEmbedded(BicepResource);

        var apps = ContainerAppDeclaration.Matches(bicep);
        apps.Count.Should().BeGreaterThanOrEqualTo(
            MinimumContainerApps,
            because: "main.bicep must declare every deployable as a Microsoft.App/containerApps resource, so the tag check is not vacuous");

        var untagged = apps
            .Where(static m => !m.Groups["tags"].Value.Contains("service:", StringComparison.Ordinal))
            .Select(static m => m.Groups["name"].Value)
            .ToArray();

        untagged.Should().BeEmpty(
            because: "each container app's tags line must carry a `service:` key (normally a union of commonTags with a service key), so its cost is attributable per service (untagged: "
                + string.Join(", ", untagged) + ")");
    }

    /// <summary>
    /// Each per-service database carries the same <c>service</c> dimension as the container app that
    /// owns it, derived from the database name with <see cref="DatabaseNamePrefix"/> removed. Two
    /// checks: every non-<c>existing</c> <c>Microsoft.Sql/servers/databases</c> resource declares a
    /// <c>tags:</c> line carrying a <c>service:</c> key inside its own body (so a database added outside
    /// the per-service loop cannot ship untagged), and the per-service loop keeps the union shape.
    /// </summary>
    [Fact]
    public void ServiceDatabases_CarryTheServiceTagOfTheOwningApp()
    {
        DatabaseNamePrefix.Should().NotBeNullOrWhiteSpace(
            because: "the database tag is derived by stripping the repo's database-name prefix, so the prefix must be named");

        var bicep = ReadEmbedded(BicepResource);

        var databases = DatabaseDeclaration.Matches(bicep);
        databases.Count.Should().BeGreaterThanOrEqualTo(
            1,
            because: "main.bicep must declare the per-service databases as Microsoft.Sql/servers/databases resources, so the tag check is not vacuous");

        var untagged = databases
            .Where(m => !ServiceTagLine.IsMatch(ResourceBody(bicep, m)))
            .Select(static m => m.Groups["name"].Value)
            .ToArray();

        untagged.Should().BeEmpty(
            because: "every database resource's own body must carry a tags line with a `service:` key, so its storage cost is attributable per service (untagged: "
                + string.Join(", ", untagged) + ")");

        var expected = $"tags: union(commonTags, {{ service: toLower(replace(dbName, '{DatabaseNamePrefix}', '')) }})";

        bicep.Should().Contain(
            expected,
            because: "each per-service database carries the same service dimension as the container app that owns it, so one cost report covers compute and storage per service");
    }

    /// <summary>
    /// The text of a top-level resource from the end of its header up to its closing line (the first
    /// line that starts with <c>}</c> or <c>]</c> at column 0), or to the end of the template.
    /// </summary>
    private static string ResourceBody(string bicep, Match header)
    {
        var start = header.Index + header.Length;
        var close = TopLevelClose.Match(bicep, start);
        return close.Success ? bicep[start..close.Index] : bicep[start..];
    }

    private string ReadEmbedded(string logicalName)
    {
        using var stream = ResourceAssembly.GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException($"{logicalName} must be embedded as a resource in {ResourceAssembly.GetName().Name} for the cost-tag gate to run");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // A container-app resource header, then up to three body lines before its tags: line (name and
    // location normally sit between them). A resource with no tags: line in that window still
    // matches, with an empty tags group, so it is reported as untagged rather than skipped. The
    // header body may be plain ('= {'), conditional ('= if (cond) {'), looped ('= [for x in xs: {')
    // or both ('= [for x in xs: if (cond) {'), so an optional or per-item app is not skipped.
    [GeneratedRegex(@"^resource (?<name>\w+) 'Microsoft\.App/containerApps@[^']+' = (?:\[for [^\r\n]*?:\s*)?(?:if\s*\([^\r\n]*\)\s*)?\{\r?\n(?:(?:[^\r\n]*\r?\n){0,3}?\s*(?<tags>tags:[^\r\n]*))?", RegexOptions.Multiline | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ContainerAppDeclaration { get; }

    // A database resource header that declares (not references) a database: the 'existing' keyword
    // marks a lookup of a database the template does not own (the server's master database), and the
    // '@' right after 'databases' keeps child types (backup policies, auditing settings) out.
    [GeneratedRegex(@"^resource (?<name>\w+) 'Microsoft\.Sql/servers/databases@[^']+' (?!existing\b)", RegexOptions.Multiline | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DatabaseDeclaration { get; }

    // A tags: line carrying a service: key, anywhere in a resource body.
    [GeneratedRegex(@"^\s*tags:[^\r\n]*service:", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ServiceTagLine { get; }

    // The closing line of a top-level resource: '}' or ']' at column 0.
    [GeneratedRegex(@"^[\]}]", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TopLevelClose { get; }
}
