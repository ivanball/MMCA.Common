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
/// </list>
/// Apply only to genuine data-subject PII (e.g. an account holder's email/name), not to public
/// content that merely happens to contain a name (e.g. a conference speaker profile sourced from a
/// public agenda, whose erasure obligation — if any — flows through the linked user account).
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
public sealed class PiiAttribute : Attribute;
