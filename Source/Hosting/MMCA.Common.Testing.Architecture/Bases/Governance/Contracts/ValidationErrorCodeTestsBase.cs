namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Validation wire-code fitness function: no validation error code a client receives is a
/// FluentValidation default (the validator's class name, such as <c>NotEmptyValidator</c>).
/// <c>ToErrors</c> replaces a default code with <c>{PropertyPath}.{Rule}</c> (<c>Email.Required</c>),
/// so the rule fails only on the shapes that bypass it: a hand-written code ending in
/// <c>Validator</c>, and a read of <c>ValidationFailure.ErrorCode</c> that forwards the raw code
/// (see <see cref="ArchitectureRules.ValidationErrorCodesAreNotValidatorNames"/>).
/// </summary>
/// <remarks>
/// Subclass it next to your repo's other architecture tests, supplying the same <see cref="Map"/>.
/// Every assembly of the map is read, framework layers included. A code built at run time cannot be
/// read statically and is not judged.
/// </remarks>
public abstract class ValidationErrorCodeTestsBase
{
    protected abstract IArchitectureMap Map { get; }

    [Fact]
    public void ValidationErrorCodes_ShouldNotBe_FluentValidationDefaults() =>
        ArchitectureRules.ValidationErrorCodesAreNotValidatorNames(Map);
}
