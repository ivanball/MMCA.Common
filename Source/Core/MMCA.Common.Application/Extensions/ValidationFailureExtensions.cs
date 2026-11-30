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
        /// code the rule set explicitly passes through unchanged.
        /// </remarks>
        /// <param name="source">The source identifier (typically the handler or validator name).</param>
        /// <returns>An enumerable of domain errors.</returns>
        public IEnumerable<Error> ToErrors(string source)
            => result.Errors.Select(f =>
                Error.Validation(WireCode(f), f.ErrorMessage, source, f.PropertyName));
    }

    /// <summary>
    /// The code a failure answers under on the wire: its own code, unless that is a FluentValidation
    /// default, in which case the code is synthesized from the property path and the rule.
    /// </summary>
    private static string WireCode(ValidationFailure failure)
    {
        var code = failure.ErrorCode;
        if (string.IsNullOrEmpty(code) || !code.EndsWith(DefaultCodeSuffix, StringComparison.Ordinal))
        {
            return code;
        }

        var rule = RuleWords.TryGetValue(code, out var word)
            ? word
            : code[..^DefaultCodeSuffix.Length];
        if (rule.Length == 0)
        {
            rule = "Invalid";
        }

        return string.IsNullOrEmpty(failure.PropertyName) ? rule : $"{failure.PropertyName}.{rule}";
    }
}
