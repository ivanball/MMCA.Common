using System.Collections.Frozen;
using FluentValidation.Results;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Extensions;

/// <summary>
/// Extension methods for converting FluentValidation results to domain <see cref="Error"/> instances.
/// </summary>
public static class ValidationFailureExtensions
{
    /// <summary>The suffix every FluentValidation default error code carries (the validator's class name).</summary>
    private const string DefaultCodeSuffix = "Validator";

    /// <summary>The rule word for a failure whose rule has no more specific word, or no code at all.</summary>
    private const string InvalidRule = "Invalid";

    /// <summary>
    /// The property-path segment a request-wrapping command's validator puts in front of every request
    /// property (<c>ICommandWithRequest&lt;TRequest&gt;.Request</c>).
    /// </summary>
    private const string RequestSegment = "Request.";

    /// <summary>
    /// The rule word for each FluentValidation default code whose class name does not read as one.
    /// A default code missing here falls back to its class name without the <c>Validator</c> suffix.
    /// </summary>
    private static readonly FrozenDictionary<string, string> RuleWords = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["NotEmptyValidator"] = "Required",
        ["NotNullValidator"] = "Required",
        ["MaximumLengthValidator"] = "MaxLength",
        ["MinimumLengthValidator"] = "MinLength",
        ["LengthValidator"] = "Length",
        ["ExactLengthValidator"] = "Length",
        ["EmailValidator"] = "Email",
        ["RegularExpressionValidator"] = "Format",
        ["PredicateValidator"] = "Invalid",
        ["AsyncPredicateValidator"] = "Invalid",
        ["InclusiveBetweenValidator"] = "Range",
        ["ExclusiveBetweenValidator"] = "Range",
        ["StringEnumValidator"] = "Enum",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    extension(ValidationResult result)
    {
        /// <summary>
        /// Converts FluentValidation failures into domain <see cref="Error"/> instances
        /// with the <see cref="Error.Validation"/> error type.
        /// </summary>
        /// <remarks>
        /// A rule that sets no code of its own carries FluentValidation's default, the validator's
        /// class name (<c>NotEmptyValidator</c>), which is an implementation detail, not a contract.
        /// Such a code is replaced by <c>{PropertyPath}.{Rule}</c> (<c>Email.Required</c>,
        /// <c>Address.City.MaxLength</c>), or by the rule word alone for a rule with no property. A
        /// code the rule set explicitly passes through unchanged. A failure with no code at all (a
        /// <c>Custom</c> rule or an <c>AddFailure</c> call that sets none) answers under
        /// <c>{PropertyPath}.Invalid</c>, or <c>Invalid</c> alone, never under an empty code.
        /// </remarks>
        /// <param name="source">The source identifier (typically the handler or validator name).</param>
        /// <returns>An enumerable of domain errors.</returns>
        public IEnumerable<Error> ToErrors(string source)
            => ToGateErrors(result, source, requestWrapped: false);
    }

    /// <summary>
    /// Converts FluentValidation failures into domain errors for the validation gate, which knows
    /// whether the validated type wraps a request DTO.
    /// </summary>
    /// <param name="result">The validation result.</param>
    /// <param name="source">The source identifier (typically the validated type's name).</param>
    /// <param name="requestWrapped">
    /// <see langword="true"/> when the validated type is an <c>ICommandWithRequest&lt;TRequest&gt;</c>
    /// command, whose request rules report a <c>Request.</c> property path. The leading
    /// <c>Request.</c> segment is dropped from a synthesized code only, so a default-coded rule
    /// answers under the same code (<c>Email.Required</c>) whether its validator ran over the bare
    /// request or over the command that embeds it. <see cref="Error.Target"/> keeps the full path.
    /// </param>
    /// <returns>An enumerable of domain errors.</returns>
    internal static IEnumerable<Error> ToGateErrors(ValidationResult result, string source, bool requestWrapped)
    {
        // One call shape for the code argument, so the error-resource scan recognises this site as
        // the pass-through it is (the code comes from the failure, not from a literal here).
        string WireCode(ValidationFailure failure) => SynthesizeWireCode(failure, requestWrapped);

        return result.Errors.Select(f =>
            Error.Validation(WireCode(f), f.ErrorMessage, source, f.PropertyName));
    }

    /// <summary>
    /// The code a failure answers under on the wire: its own code, unless that is a FluentValidation
    /// default or missing, in which case the code is synthesized from the property path and the rule.
    /// </summary>
    private static string SynthesizeWireCode(ValidationFailure failure, bool requestWrapped)
    {
        var code = failure.ErrorCode;
        string rule;
        if (string.IsNullOrWhiteSpace(code))
        {
            rule = InvalidRule;
        }
        else if (code.EndsWith(DefaultCodeSuffix, StringComparison.Ordinal))
        {
            rule = RuleWord(code);
        }
        else
        {
            return code;
        }

        var path = failure.PropertyName;
        if (requestWrapped
            && !string.IsNullOrEmpty(path)
            && path.Length > RequestSegment.Length
            && path.StartsWith(RequestSegment, StringComparison.Ordinal))
        {
            path = path[RequestSegment.Length..];
        }

        return string.IsNullOrEmpty(path) ? rule : $"{path}.{rule}";
    }

    /// <summary>The rule word for a FluentValidation default code.</summary>
    private static string RuleWord(string defaultCode)
    {
        var rule = RuleWords.TryGetValue(defaultCode, out var word)
            ? word
            : defaultCode[..^DefaultCodeSuffix.Length];
        return rule.Length == 0 ? InvalidRule : rule;
    }
}
