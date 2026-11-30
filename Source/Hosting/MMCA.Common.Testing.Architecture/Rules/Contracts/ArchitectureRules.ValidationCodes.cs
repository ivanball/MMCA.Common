using System.Reflection.Emit;
using MMCA.Common.Testing.Architecture.Metadata;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>The suffix every FluentValidation default error code carries (the validator's class name).</summary>
    private const string ValidatorCodeSuffix = "Validator";

    /// <summary>FluentValidation's rule-builder extensions, whose <c>WithErrorCode</c> sets a rule's code.</summary>
    private const string DefaultValidatorOptionsFullName = "FluentValidation.DefaultValidatorOptions";

    /// <summary>FluentValidation's failure type, whose <c>ErrorCode</c> carries the default code when no rule set one.</summary>
    private const string ValidationFailureFullName = "FluentValidation.Results.ValidationFailure";

    /// <summary>The framework's one sanctioned reader of the raw code: <c>ToErrors</c> synthesizes a real code from it.</summary>
    private const string ValidationFailureExtensionsFullName = "MMCA.Common.Application.Extensions.ValidationFailureExtensions";

    /// <summary>
    /// No validation error code that reaches a client is a FluentValidation default. A rule that sets
    /// no code answers under its validator's class name (<c>NotEmptyValidator</c>), an implementation
    /// detail a client then switches on; <c>ToErrors</c> replaces such a code with
    /// <c>{PropertyPath}.{Rule}</c>. This rule fails on the shapes that put a default code on the wire
    /// anyway, across every assembly of the map:
    /// <list type="bullet">
    /// <item><description>a literal code ending in <c>Validator</c> passed to <c>WithErrorCode</c>, assigned to <c>ValidationFailure.ErrorCode</c>, or passed to an <c>Error</c> factory;</description></item>
    /// <item><description>any read of <c>ValidationFailure.ErrorCode</c> outside <c>ToErrors</c>, which forwards the raw code instead of the synthesized one.</description></item>
    /// </list>
    /// </summary>
    /// <param name="map">The repo's architecture map.</param>
    public static void ValidationErrorCodesAreNotValidatorNames(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        var violations = new List<string>();

        foreach (var location in AllMapAssemblyLocations(map))
        {
            var module = MetadataModule.Load(location);

            foreach (var type in module.Types)
            {
                foreach (var method in type.Methods.Where(m => m.HasBody))
                {
                    CollectValidatorNamedCodesIn(type, method, violations);
                }
            }
        }

        ArchitectureAssert.NoViolations(
            violations.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            "a validation error code is a client contract, and a FluentValidation default code (the "
                + "validator's class name) is not one. Give the rule a code with WithErrorCode, or let "
                + "ToErrors synthesize {PropertyPath}.{Rule}, and never forward ValidationFailure.ErrorCode "
                + "to the wire yourself");
    }

    /// <summary>Every on-disk assembly of the map, de-duplicated.</summary>
    private static IEnumerable<string> AllMapAssemblyLocations(IArchitectureMap map) =>
        map.Layers
            .Select(layer => layer.Assembly.Location)
            .Where(location => !string.IsNullOrEmpty(location) && File.Exists(location))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads every code-setting call and every raw code read inside one method body.</summary>
    private static void CollectValidatorNamedCodesIn(MetadataType type, MetadataMethod method, List<string> violations)
    {
        foreach (var instruction in method.Instructions)
        {
            if (instruction.Operand is not MethodOperand callee)
            {
                continue;
            }

            var declaringType = callee.DeclaringType?.FullName;

            if (string.Equals(declaringType, ValidationFailureFullName, StringComparison.Ordinal)
                && string.Equals(callee.Name, "get_ErrorCode", StringComparison.Ordinal)
                && !string.Equals(OwnerName(type), ValidationFailureExtensionsFullName, StringComparison.Ordinal))
            {
                violations.Add($"  - {OwnerName(type)}.{method.Name} reads ValidationFailure.ErrorCode, the raw FluentValidation code");
                continue;
            }

            var code = CodeArgument(instruction, callee, declaringType);
            if (code is not null && code.EndsWith(ValidatorCodeSuffix, StringComparison.Ordinal))
            {
                violations.Add($"  - \"{code}\" in {OwnerName(type)}.{method.Name}");
            }
        }
    }

    /// <summary>
    /// The literal code a call sets, or null when the call sets no code or the code is not a literal.
    /// <c>WithErrorCode</c> and the <c>ErrorCode</c> setter take the code last, so it is the value
    /// pushed just before the call; an <c>Error</c> factory takes it first.
    /// </summary>
    private static string? CodeArgument(IlInstruction call, MethodOperand callee, string? declaringType)
    {
        var setsWithErrorCode = string.Equals(declaringType, DefaultValidatorOptionsFullName, StringComparison.Ordinal)
            && string.Equals(callee.Name, "WithErrorCode", StringComparison.Ordinal);
        var setsFailureCode = string.Equals(declaringType, ValidationFailureFullName, StringComparison.Ordinal)
            && string.Equals(callee.Name, "set_ErrorCode", StringComparison.Ordinal);

        IlInstruction? pushed = null;
        if (setsWithErrorCode || setsFailureCode)
        {
            pushed = call.Previous;
        }
        else if (IsErrorFactory(callee))
        {
            pushed = PurePushArgument(call, callee.ParameterTypes.Length);
        }

        return pushed is { Operand: string literal } && pushed.OpCode == OpCodes.Ldstr ? literal : null;
    }
}
