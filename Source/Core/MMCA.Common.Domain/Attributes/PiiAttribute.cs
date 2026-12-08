using Microsoft.Extensions.Compliance.Classification;

namespace MMCA.Common.Domain.Attributes;

/// <summary>
/// Marks a property as personally identifiable information (PII) belonging to a data subject.
/// Several governance mechanisms rely on this marker, among them:
/// <list type="bullet">
///   <item>An architecture fitness test asserts that any entity declaring a <see cref="PiiAttribute"/>
///   property also implements <c>IAnonymizable</c>, so a data subject's personal data always has a
///   right-to-erasure path — reconciling soft-delete with GDPR/CCPA erasure (see ADR-005).</item>
///   <item>The audit trail records the <c>PiiRedactor.RedactedToken</c> placeholder in place of the old
///   and new values of a <see cref="PiiAttribute"/>-marked member, so the change history never becomes a
///   second, unerasable copy of the data subject's PII.</item>
///   <item>Further fitness rules check the reverse of the first (a property <c>Anonymize()</c>
///   overwrites carries the marker), require a property whose name says it holds personal data to
///   carry the marker unless it is allow-listed with a reason, and reconcile every marked member
///   with the <c>PRIVACY.md</c> inventory in both directions.</item>
///   <item>Log redaction: the attribute is a <see cref="DataClassificationAttribute"/> carrying
///   <see cref="PiiClassification"/>, so a marked property logged through a source-generated logger
///   (a <c>[LoggerMessage]</c> method taking the object with <c>[LogProperties]</c>) is emitted as a
///   classified tag, and the redaction <c>AddServiceDefaults</c> enables erases its value.</item>
/// </list>
/// Apply only to genuine data-subject PII (e.g. an account holder's email/name), not to public
/// content that merely happens to contain a name (e.g. a conference speaker profile sourced from a
/// public agenda, whose erasure obligation — if any — flows through the linked user account).
/// </summary>
/// <remarks>
/// <b>What log redaction covers, and what it does not.</b> Only source-generated logging sees the
/// classification: the extended logging generator from <c>Microsoft.Extensions.Telemetry.Abstractions</c>
/// reads it at compile time, so the project declaring the <c>[LoggerMessage]</c> method must reference
/// that package directly (its generator does not flow transitively). A marked value passed to an
/// ad-hoc call (<c>logger.LogInformation("{User}", user)</c>), destructured by a logging library,
/// interpolated into a message string or serialized by hand is NOT classified and NOT redacted.
/// </remarks>
[AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
public sealed class PiiAttribute : DataClassificationAttribute
{
    /// <summary>The taxonomy <see cref="PiiClassification"/> belongs to.</summary>
    public const string TaxonomyName = "MMCA";

    /// <summary>
    /// Initializes a new instance of the <see cref="PiiAttribute"/> class, classified as
    /// <see cref="PiiClassification"/>.
    /// </summary>
    public PiiAttribute()
        : base(PiiClassification)
    {
    }

    /// <summary>
    /// Gets the data classification every <see cref="PiiAttribute"/> carries: the <c>Pii</c> value in
    /// the <see cref="TaxonomyName"/> taxonomy. A host maps it to a redactor of its choice with
    /// <c>AddRedaction(r =&gt; r.SetRedactor&lt;TRedactor&gt;(new DataClassificationSet(PiiAttribute.PiiClassification)))</c>;
    /// without such a mapping the service defaults erase it.
    /// </summary>
    public static DataClassification PiiClassification { get; } = new(TaxonomyName, "Pii");
}
