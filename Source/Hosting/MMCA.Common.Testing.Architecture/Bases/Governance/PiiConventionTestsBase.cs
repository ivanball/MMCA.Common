namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// GDPR/CCPA right-to-erasure fitness functions (ADR-005), in three directions:
/// <list type="bullet">
///   <item>Forward: any domain entity that declares a <c>[Pii]</c>-marked property must implement
///   <c>IAnonymizable</c> so it has an erasure path.</item>
///   <item>Reverse: whatever <c>Anonymize()</c> actually overwrites must carry <c>[Pii]</c>, checked
///   behaviorally over <see cref="AnonymizableSamples"/>, plus a coverage fact that every
///   <c>IAnonymizable</c> entity in the module Domain assemblies has a sample.</item>
///   <item>Marking: every <see cref="string"/> property of <see cref="PersonalDataTypes"/> whose name says it
///   holds a person's email, name, phone number or address carries <c>[Pii]</c>, on any type, erasable
///   or not, unless <see cref="UnmarkedPersonalDataAllowList"/> names it with a reason. This is the only
///   fact that starts from an UNMARKED member, so it catches a new <c>Email</c> on a type the other
///   facts never reach.</item>
/// </list>
/// </summary>
/// <remarks>
/// The coverage fact scans the MODULE Domain assemblies only (<see cref="IArchitectureMap.ModuleDomain"/>):
/// the framework's own anonymizable types are checked once, in MMCA.Common's own subclass, rather than
/// re-sampled in every consumer. A repo with no <c>IAnonymizable</c> module entity passes both reverse
/// facts with the default empty table. The marking fact is a name convention, not a proof: it judges
/// <see cref="string"/> properties only, so a value object (an <c>Email</c> type) is outside it.
/// </remarks>
public abstract class PiiConventionTestsBase
{
    private static readonly IReadOnlyDictionary<Type, Func<object>> NoSamples = new Dictionary<Type, Func<object>>();

    private static readonly IReadOnlyDictionary<string, string> NoAllowList = new Dictionary<string, string>();

    private static readonly string[] DefaultContactFragments = ["Email", "Phone", "Address"];

    private static readonly string[] DefaultPersonNameSuffixes =
    [
        "FirstName", "LastName", "MiddleName", "FullName", "DisplayName", "UserName", "GivenName",
        "FamilyName", "Surname",
    ];

    protected abstract IArchitectureMap Map { get; }

    /// <summary>
    /// Gets one sample per <c>IAnonymizable</c> entity: the entity type mapped to a factory that builds
    /// it through its own domain factory, populated so that every erasable field starts at a value the
    /// erasure has to move. Defaults to empty. Typed <see cref="object"/> because this package takes no
    /// framework reference; the factory must return an instance of its key type.
    /// </summary>
    protected virtual IReadOnlyDictionary<Type, Func<object>> AnonymizableSamples => NoSamples;

    /// <summary>
    /// Gets the types the marking fact scans. Defaults to every loadable type of the module Domain
    /// assemblies; override to narrow it to, or extend it with, specific namespaces (for example a
    /// framework Application namespace that holds account data).
    /// </summary>
    protected virtual IEnumerable<Type> PersonalDataTypes => Map.ModuleDomain().SelectMany(a => a.LoadableTypes);

    /// <summary>
    /// Gets the name fragments (contained, case-insensitive) that mark a contact detail. Defaults to
    /// <c>Email</c>, <c>Phone</c> and <c>Address</c>.
    /// </summary>
    protected virtual IReadOnlyCollection<string> PersonalDataContactFragments => DefaultContactFragments;

    /// <summary>
    /// Gets the name endings (case-insensitive) that mark a person's name. Defaults to <c>FirstName</c>,
    /// <c>LastName</c>, <c>MiddleName</c>, <c>FullName</c>, <c>DisplayName</c>, <c>UserName</c>,
    /// <c>GivenName</c>, <c>FamilyName</c> and <c>Surname</c>. A bare <c>Name</c> is deliberately not one:
    /// it usually names a role, product, event or file.
    /// </summary>
    protected virtual IReadOnlyCollection<string> PersonalDataNameSuffixes => DefaultPersonNameSuffixes;

    /// <summary>
    /// Gets the members that hold personal data by name yet stay unmarked on purpose (published program
    /// content such as a speaker's public name), keyed <c>Namespace.Type.Property</c> and mapped to the
    /// written reason. An entry that stops naming an unmarked member fails the fact. Defaults to empty.
    /// </summary>
    protected virtual IReadOnlyDictionary<string, string> UnmarkedPersonalDataAllowList => NoAllowList;

    /// <summary>
    /// Gets the minimum number of personal-data members the marking scan must find, so a drifted
    /// <see cref="PersonalDataTypes"/> or name list cannot let the marking fact pass without reading
    /// anything. Defaults to 0 (no floor); raise it to the repo's known count.
    /// </summary>
    protected virtual int MinimumPersonalDataMembers => 0;

    [Fact]
    public void EntitiesWithPiiProperties_ShouldImplement_IAnonymizable() => ArchitectureRules.EntitiesWithPiiImplementAnonymizable(Map);

    [Fact]
    public void EveryAnonymizableDomainEntity_IsCoveredBySample() =>
        ArchitectureRules.AnonymizableEntitiesAreCoveredBySamples(
            Map.ModuleDomain().SelectMany(a => a.LoadableTypes),
            AnonymizableSamples);

    [Fact]
    public void PropertiesOverwrittenByAnonymize_MustCarryPii() =>
        ArchitectureRules.PropertiesOverwrittenByAnonymizeCarryPii(AnonymizableSamples);

    [Fact]
    public void PersonalDataMembers_AreDiscovered_GateIsNotVacuous() =>
        PersonalDataMembers().Count.Should().BeGreaterThanOrEqualTo(
            MinimumPersonalDataMembers,
            because: "the [Pii] marking fact must actually read personal-data members; finding fewer means the scanned types or the name lists drifted and the fact checks nothing");

    [Fact]
    public void PersonalDataMembers_ShouldCarry_PiiAttribute() =>
        ArchitectureRules.PersonalDataMembersCarryPii(PersonalDataMembers(), UnmarkedPersonalDataAllowList);

    private List<PropertyInfo> PersonalDataMembers() =>
        ArchitectureRules.PersonalDataMembers(PersonalDataTypes, PersonalDataContactFragments, PersonalDataNameSuffixes);
}
