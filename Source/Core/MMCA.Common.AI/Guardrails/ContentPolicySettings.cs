using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MMCA.Common.AI.Guardrails;

/// <summary>
/// The configuration surface of <see cref="ContentPolicyGuardrail"/>, bound from the
/// <c>Ai:ContentPolicy</c> section by <c>AddContentPolicyGuardrail(configuration)</c>.
/// <para>
/// Deliberately a section of its own rather than more properties on <see cref="AiSettings"/>: a
/// host that never calls the registration method has nothing to configure and nothing to read, so
/// adopting the rest of the AI package stays exactly as cheap as it was.
/// </para>
/// </summary>
/// <remarks>
/// The built-in injection markers are code, not configuration: they are the small, precise list the
/// framework is willing to defend, and a host that disagrees with one of them turns the whole check
/// off rather than editing it in a settings file. What IS configurable is the part that depends on
/// the application: extra request patterns for the vocabulary of its own domain, and response
/// patterns for the strings its answers must never contain.
/// <para>
/// <b>Why <see cref="BlockedResponsePatterns"/> ships empty.</b> What an answer must never say is
/// a fact about the application, not about language models: an internal project code name, a
/// customer identifier format, a price the model must not quote. There is no response pattern the
/// framework could ship that is right for every host and wrong for none, and a guessed default
/// would refuse legitimate answers in one application while protecting nothing in another. So the
/// framework ships the mechanism (the buffered and streamed response inspection, the index-only
/// block reason, the startup validation) and each host supplies its own patterns here, or registers
/// its own response <see cref="Chat.IChatGuardrail"/> when a regular expression is the wrong tool.
/// </para>
/// </remarks>
public sealed class ContentPolicySettings : IValidatableObject
{
    /// <summary>Configuration section name, relative to the root.</summary>
    public const string SectionName = "Ai:ContentPolicy";

    /// <summary>The placeholder written in place of a marker when none is configured.</summary>
    public const string DefaultRedactionPlaceholder = "[redacted-instruction]";

    /// <summary>
    /// What to do when user-role content carries a prompt-injection marker.
    /// <see cref="ContentPolicyInjectionMode.Redact"/> by default.
    /// </summary>
    public ContentPolicyInjectionMode InjectionMode { get; init; } = ContentPolicyInjectionMode.Redact;

    /// <summary>
    /// Extra .NET regular expressions, as source text, merged with the built-in marker list and
    /// applied to user-role content exactly as the built-ins are. Empty by default.
    /// </summary>
    /// <remarks>
    /// Matched case-insensitively and with a match timeout, like the built-ins. An entry that does
    /// not compile fails validation at startup rather than on a user's request.
    /// </remarks>
    public IReadOnlyList<string> AdditionalRequestPatterns { get; init; } = [];

    /// <summary>
    /// .NET regular expressions, as source text, that an answer must not match. Empty by default,
    /// which switches the response half of the policy off.
    /// </summary>
    /// <remarks>
    /// This is the half that cannot be expressed as redaction: a model that has already said the
    /// thing cannot unsay it, so the only available answer is to refuse the response. The block
    /// reason names the pattern by index and never echoes the text that matched, because the reason
    /// reaches the caller and the point of the rule was that the text should not.
    /// <para>
    /// Empty by design, not by omission: response patterns are domain-specific (what one
    /// application's answers must never contain is ordinary text in another), so the framework
    /// ships the mechanism and no patterns. Each host supplies the patterns for its own domain
    /// here, or registers its own response <see cref="Chat.IChatGuardrail"/> when a regular
    /// expression is the wrong tool. The prompt-injection half of the policy does not depend on
    /// this list and runs either way.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> BlockedResponsePatterns { get; init; } = [];

    /// <summary>
    /// What replaces a marker match in <see cref="ContentPolicyInjectionMode.Redact"/> mode, inserted
    /// as literal text (a <c>$</c> sequence is not a regex substitution).
    /// Defaults to <see cref="DefaultRedactionPlaceholder"/>.
    /// </summary>
    /// <remarks>
    /// A visible placeholder rather than an empty string on purpose: the model should be able to
    /// see that something was removed, and a reviewer reading a trace should be able to tell a
    /// redaction from a sentence the user never wrote.
    /// </remarks>
    [Required]
    public string RedactionPlaceholder { get; init; } = DefaultRedactionPlaceholder;

    /// <summary>The streamed hold-back window used when none is configured, in characters.</summary>
    public const int DefaultStreamedHoldBackCharacters = 128;

    /// <summary>The largest streamed hold-back window validation accepts, in characters.</summary>
    public const int MaxStreamedHoldBackCharacters = 4096;

    /// <summary>
    /// How many characters of a streamed answer are held back unreleased, so that a
    /// <see cref="BlockedResponsePatterns"/> match split across two updates is still caught.
    /// Defaults to <see cref="DefaultStreamedHoldBackCharacters"/>; <c>0</c> inspects each update on
    /// its own and releases it at once. Validated to lie between <c>0</c> and
    /// <see cref="MaxStreamedHoldBackCharacters"/>.
    /// </summary>
    /// <remarks>
    /// On the streamed path every update is inspected joined to the last N characters before it,
    /// and an update is released only once its text has left that window, so the caller receives
    /// the answer N characters (plus at most one update) behind the provider. A match no longer
    /// than N is therefore always seen whole before any of its text is released.
    /// <para>
    /// <b>The limit:</b> a match longer than N can straddle text that has already been released,
    /// and the joined inspection never sees it whole, so it is missed on the streamed path. A host
    /// whose patterns can match more than N characters either raises N or uses the buffered path,
    /// which inspects the whole answer. With <see cref="BlockedResponsePatterns"/> empty nothing is
    /// held back whatever this value is, because there is nothing to inspect the answer for.
    /// </para>
    /// </remarks>
    [Range(0, MaxStreamedHoldBackCharacters)]
    public int StreamedHoldBackCharacters { get; init; } = DefaultStreamedHoldBackCharacters;

    /// <summary>
    /// Fails the host at startup when a configured pattern is not a valid .NET regular expression,
    /// naming the offending pattern.
    /// </summary>
    /// <param name="validationContext">The validation context (unused: every rule here is local).</param>
    /// <returns>One result per unusable pattern; empty when the settings are usable.</returns>
    /// <remarks>
    /// A bad pattern is a deployment failure rather than a first-request one for the same reason the
    /// guardrail requirement is: a policy that throws the first time a user trips it is not a
    /// policy, and the person who can fix a typo in a settings file is the one deploying it.
    /// </remarks>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var result in ValidatePatterns(AdditionalRequestPatterns, nameof(AdditionalRequestPatterns)))
        {
            yield return result;
        }

        foreach (var result in ValidatePatterns(BlockedResponsePatterns, nameof(BlockedResponsePatterns)))
        {
            yield return result;
        }
    }

    private static IEnumerable<ValidationResult> ValidatePatterns(IReadOnlyList<string> patterns, string memberName)
    {
        if (patterns is null)
        {
            yield break;
        }

        for (var index = 0; index < patterns.Count; index++)
        {
            var failure = DescribeFailure(patterns[index]);
            if (failure is not null)
            {
                yield return new ValidationResult(
                    $"{SectionName}:{memberName}[{index.ToString(CultureInfo.InvariantCulture)}] is not a valid "
                    + ".NET regular expression. "
                    + $"Pattern: '{patterns[index]}'. {failure}",
                    [memberName]);
            }
        }
    }

    private static string? DescribeFailure(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "An empty pattern matches everything, which is never what a policy meant.";
        }

        try
        {
            _ = new Regex(pattern, ContentPolicyGuardrail.ConfiguredPatternOptions, ContentPolicyGuardrail.MatchTimeout);
            return null;
        }
        catch (ArgumentException exception)
        {
            return exception.Message;
        }
    }
}
