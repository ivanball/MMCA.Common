using System.Globalization;
using System.Linq.Expressions;
using FluentValidation;
using MMCA.Common.Domain.Invariants;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Validation;

/// <summary>
/// Applies an optional error code to a rule without changing the rule when none is supplied.
/// </summary>
/// <remarks>
/// Every rule class in this file takes an optional <c>errorCode</c>, so a module validator that needs
/// a machine-readable code composes these bases instead of re-writing the rule by hand. The code,
/// when given, is applied to <b>every</b> rule the class declares for the field,
/// so one field answers under one code. A rule class that declares more than one rule also takes an
/// optional <c>codePrefix</c> instead: each rule then answers under <c>{codePrefix}.{Rule}</c>
/// (<c>Register.Password.MinLength</c>), so a field whose bounds must answer under distinct codes
/// composes the same rule class rather than re-declaring its rules.
/// </remarks>
internal static class OptionalErrorCodeExtensions
{
    /// <summary>
    /// Applies <c>{codePrefix}.{ruleName}</c> when a prefix is supplied, otherwise the single
    /// <paramref name="errorCode"/> (or nothing, when that is <see langword="null"/> too).
    /// </summary>
    /// <typeparam name="T">The type being validated.</typeparam>
    /// <typeparam name="TProperty">The type of the property the rule applies to.</typeparam>
    /// <param name="rule">The rule to apply the code to.</param>
    /// <param name="errorCode">The one code for every rule of the field, or <see langword="null"/>.</param>
    /// <param name="codePrefix">The prefix each rule appends its own name to, or <see langword="null"/>.</param>
    /// <param name="ruleName">The rule's name, appended to the prefix (<c>Required</c>, <c>MaxLength</c>).</param>
    /// <returns>The same rule, carrying the resolved code when there is one.</returns>
    internal static IRuleBuilderOptions<T, TProperty> WithRuleCode<T, TProperty>(
        this IRuleBuilderOptions<T, TProperty> rule, string? errorCode, string? codePrefix, string ruleName)
        => codePrefix is null ? rule.WithOptionalErrorCode(errorCode) : rule.WithErrorCode($"{codePrefix}.{ruleName}");

    /// <summary>
    /// Refuses a rule class given both a single error code and a code prefix: the two describe
    /// different code shapes, so accepting both would silently drop one.
    /// </summary>
    /// <param name="errorCode">The single error code argument.</param>
    /// <param name="codePrefix">The code prefix argument.</param>
    /// <exception cref="ArgumentException">Both arguments are supplied.</exception>
    internal static void EnsureOneCodeShape(string? errorCode, string? codePrefix)
    {
        if (errorCode is not null && codePrefix is not null)
        {
            throw new ArgumentException(
                "Supply either errorCode (one code for every rule of the field) or codePrefix (one code per rule), not both.",
                nameof(codePrefix));
        }
    }

    /// <summary>
    /// Returns <paramref name="rule"/> unchanged when <paramref name="errorCode"/> is
    /// <see langword="null"/>, preserving the behaviour of every caller that omits it.
    /// </summary>
    /// <typeparam name="T">The type being validated.</typeparam>
    /// <typeparam name="TProperty">The type of the property the rule applies to.</typeparam>
    /// <param name="rule">The rule to apply the code to.</param>
    /// <param name="errorCode">The error code, or <see langword="null"/> to leave the rule as is.</param>
    /// <returns>The same rule, carrying the error code when one was supplied.</returns>
    internal static IRuleBuilderOptions<T, TProperty> WithOptionalErrorCode<T, TProperty>(
        this IRuleBuilderOptions<T, TProperty> rule, string? errorCode)
        => errorCode is null ? rule : rule.WithErrorCode(errorCode);
}

/// <summary>
/// Reusable validation rules for a required string field with a maximum length.
/// Module-specific validators compose these via <c>Include()</c> with their domain's
/// invariant constants for max length. With a <c>codePrefix</c> the rules answer under
/// <c>{codePrefix}.Required</c> and <c>{codePrefix}.MaxLength</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the field.</typeparam>
public class RequiredStringRules<T> : AbstractValidator<T>
{
    public RequiredStringRules(Expression<Func<T, string>> selector, string fieldName, int maxLength, string? errorCode = null, string? codePrefix = null)
    {
        OptionalErrorCodeExtensions.EnsureOneCodeShape(errorCode, codePrefix);
        RuleFor(selector)
            .NotEmpty().WithMessage($"You must enter a {fieldName}").WithRuleCode(errorCode, codePrefix, "Required")
            .MaximumLength(maxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"{fieldName} cannot be longer than {maxLength} characters")).WithRuleCode(errorCode, codePrefix, "MaxLength");
    }
}

/// <summary>
/// Reusable validation rules for an optional string field with a maximum length.
/// </summary>
/// <typeparam name="T">The parent type containing the field.</typeparam>
public class OptionalStringRules<T> : AbstractValidator<T>
{
    public OptionalStringRules(Expression<Func<T, string?>> selector, string fieldName, int maxLength, string? errorCode = null)
        => RuleFor(selector)
            .MaximumLength(maxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"{fieldName} cannot be longer than {maxLength} characters")).WithOptionalErrorCode(errorCode);
}

/// <summary>
/// Reusable validation rules for a required email field: non-empty, valid format, max length.
/// With a <c>codePrefix</c> the rules answer under <c>{codePrefix}.Required</c>,
/// <c>{codePrefix}.Invalid</c> and <c>{codePrefix}.MaxLength</c>.
/// </summary>
/// <remarks>
/// The format check delegates to <see cref="EmailInvariants.EnsureEmailIsValid"/>, the check the
/// <see cref="Email"/> value object's factory runs, so an address the validator accepts is one the
/// domain accepts too, and with no code supplied a malformed address fails under the factory's own
/// code. An empty value is left to the required rule, and a value longer than
/// <see cref="EmailInvariants.MaxLength"/> to the length rule, so each failure is reported once.
/// The length rule uses the smaller of the caller's <c>maxLength</c> and
/// <see cref="EmailInvariants.MaxLength"/>, so a caller limit above the domain's cannot admit an
/// address the <see cref="Email"/> factory refuses.
/// </remarks>
/// <typeparam name="T">The parent type containing the field.</typeparam>
public class EmailRules<T> : AbstractValidator<T>
{
    /// <summary>
    /// The code the <see cref="Email"/> factory fails a malformed address with, read from the
    /// invariant itself so the two cannot drift apart.
    /// </summary>
    private static readonly string InvalidFormatCode =
        EmailInvariants.EnsureEmailIsValid("not-an-email", nameof(EmailRules<>)).Errors[0].Code;

    public EmailRules(Expression<Func<T, string>> selector, string fieldName, int maxLength, string? errorCode = null, string? codePrefix = null)
    {
        OptionalErrorCodeExtensions.EnsureOneCodeShape(errorCode, codePrefix);

        // Clamped to the Email value object's own limit: the format check skips anything longer than
        // EmailInvariants.MaxLength (leaving it to this rule), so a caller limit above it would let an
        // address through that the domain then refuses.
        var effectiveMaxLength = Math.Min(maxLength, EmailInvariants.MaxLength);
        RuleFor(selector)
            .NotEmpty().WithMessage($"You must enter a {fieldName}").WithRuleCode(errorCode, codePrefix, "Required")
            .Must(BeAWellFormedEmail).WithMessage($"You must enter a valid {fieldName}").WithErrorCode(codePrefix is null ? errorCode ?? InvalidFormatCode : $"{codePrefix}.Invalid")
            .MaximumLength(effectiveMaxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"{fieldName} cannot be longer than {effectiveMaxLength} characters")).WithRuleCode(errorCode, codePrefix, "MaxLength");
    }

    // Trimmed first, exactly as the Email factory trims before it checks.
    private static bool BeAWellFormedEmail(string? email) =>
        string.IsNullOrWhiteSpace(email)
        || email.Trim().Length > EmailInvariants.MaxLength
        || EmailInvariants.EnsureEmailIsValid(email.Trim(), nameof(EmailRules<>)).IsSuccess;
}

/// <summary>
/// Reusable validation rules for an optional absolute URL field: max length plus an absolute
/// <c>http</c>/<c>https</c> URI check. A <see langword="null"/>, empty or blank value passes
/// the URI check (it is not normalized, and its length still counts). With a <c>codePrefix</c> the rules
/// answer under <c>{codePrefix}.MaxLength</c> and <c>{codePrefix}.Invalid</c>.
/// </summary>
/// <remarks>
/// The bounded-string treatment URL fields get today accepts <c>javascript:</c> and <c>data:</c>
/// values, which become executable the moment a link or an image renders them. This rule adds the
/// scheme check to the same length bound, and delegates it to
/// <see cref="CommonInvariants.EnsureUrlIsWellFormed"/> so the validator and the domain invariant
/// answer identically.
/// </remarks>
/// <typeparam name="T">The parent type containing the field.</typeparam>
public class AbsoluteUrlRules<T> : AbstractValidator<T>
{
    public AbsoluteUrlRules(Expression<Func<T, string?>> selector, string fieldName, int maxLength, string? errorCode = null, string? codePrefix = null)
    {
        OptionalErrorCodeExtensions.EnsureOneCodeShape(errorCode, codePrefix);
        RuleFor(selector)
            .MaximumLength(maxLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"{fieldName} cannot be longer than {maxLength} characters")).WithRuleCode(errorCode, codePrefix, "MaxLength")
            .Must(BeAnAbsoluteHttpUrl).WithMessage($"{fieldName} must be an absolute http or https URL").WithRuleCode(errorCode, codePrefix, "Invalid");
    }

    private static bool BeAnAbsoluteHttpUrl(string? url) =>
        CommonInvariants.EnsureUrlIsWellFormed(url, "Url.Invalid", "Url.Invalid", nameof(AbsoluteUrlRules<>), "url").IsSuccess;
}

/// <summary>
/// Reusable validation rules for an integer field that must be positive (greater than 0).
/// </summary>
/// <typeparam name="T">The parent type containing the field.</typeparam>
public class PositiveIntRules<T> : AbstractValidator<T>
{
    public PositiveIntRules(Expression<Func<T, int>> selector, string fieldName, string? errorCode = null)
        => RuleFor(selector)
            .GreaterThan(0).WithMessage($"{fieldName} must be a positive value").WithOptionalErrorCode(errorCode);
}

/// <summary>
/// Reusable validation rules for a decimal field that must be positive (greater than 0).
/// </summary>
/// <typeparam name="T">The parent type containing the field.</typeparam>
public class PositiveDecimalRules<T> : AbstractValidator<T>
{
    public PositiveDecimalRules(Expression<Func<T, decimal>> selector, string fieldName, string? errorCode = null)
        => RuleFor(selector)
            .GreaterThan(0).WithMessage($"{fieldName} must be a positive value").WithOptionalErrorCode(errorCode);
}

/// <summary>
/// Reusable validation rules for an integer field that must be non-negative (greater than or equal to 0).
/// </summary>
/// <typeparam name="T">The parent type containing the field.</typeparam>
public class NonNegativeIntRules<T> : AbstractValidator<T>
{
    public NonNegativeIntRules(Expression<Func<T, int>> selector, string fieldName, string? errorCode = null)
        => RuleFor(selector)
            .GreaterThanOrEqualTo(0).WithMessage($"{fieldName} must be greater than or equal to 0").WithOptionalErrorCode(errorCode);
}

/// <summary>
/// Reusable validation rules for a required identifier field: the field must carry a value that is
/// not the identifier type's default.
/// </summary>
/// <remarks>
/// <c>NotEmpty</c> is the deliberate check: it rejects zero for an integer key and
/// <see cref="Guid.Empty"/> for a <see cref="Guid"/> key, which is exactly what "an id was never
/// supplied" looks like on the wire for both shapes. The field phrase is interpolated verbatim
/// into "You must specify {fieldName}", so the caller supplies the article and any qualifier:
/// "a Category", "an Event for the Session".
/// </remarks>
/// <typeparam name="T">The parent type containing the field.</typeparam>
/// <typeparam name="TId">The identifier type of the field.</typeparam>
public class RequiredIdRules<T, TId> : AbstractValidator<T>
    where TId : notnull
{
    public RequiredIdRules(Expression<Func<T, TId>> selector, string fieldName, string? errorCode = null)
        => RuleFor(selector)
            .NotEmpty().WithMessage($"You must specify {fieldName}").WithOptionalErrorCode(errorCode);
}

/// <summary>
/// Reusable validation rules for an optional identifier field: when a value is supplied it must be
/// positive. A <see langword="null"/> value passes.
/// </summary>
/// <remarks>
/// FluentValidation skips a comparison rule when the nullable property holds
/// <see langword="null"/>, so the "when provided" part needs no <c>When</c> clause and no compiled
/// selector re-evaluated per validation pass.
/// </remarks>
/// <typeparam name="T">The parent type containing the field.</typeparam>
/// <typeparam name="TId">The underlying identifier type of the nullable field.</typeparam>
public class OptionalPositiveIdRules<T, TId> : AbstractValidator<T>
    where TId : struct, IComparable<TId>, IComparable
{
    public OptionalPositiveIdRules(Expression<Func<T, TId?>> selector, string fieldName, string? errorCode = null)
        => RuleFor(selector)
            .GreaterThan(default(TId)).WithMessage($"{fieldName} must be a valid positive value when provided.").WithOptionalErrorCode(errorCode);
}

/// <summary>
/// Reusable validation rules for a password field with strong complexity requirements:
/// required, min 8, max 128, must contain uppercase, lowercase, digit, and special character.
/// The lengths and the four character classes come from <see cref="PasswordComplexity"/>, the one
/// Unicode-aware definition the client form attribute also evaluates, so the two cannot disagree.
/// With a <c>codePrefix</c> the rules answer under <c>{codePrefix}.Required</c>, <c>.MinLength</c>,
/// <c>.MaxLength</c>, <c>.Uppercase</c>, <c>.Lowercase</c>, <c>.Digit</c> and
/// <c>.SpecialCharacter</c>.
/// </summary>
/// <typeparam name="T">The parent type containing the field.</typeparam>
public class StrongPasswordRules<T> : AbstractValidator<T>
{
    public StrongPasswordRules(Expression<Func<T, string>> selector, string? errorCode = null, string? codePrefix = null)
    {
        OptionalErrorCodeExtensions.EnsureOneCodeShape(errorCode, codePrefix);
        RuleFor(selector)
            .NotEmpty().WithMessage("Password is required.").WithRuleCode(errorCode, codePrefix, "Required")
            .MinimumLength(PasswordComplexity.MinimumLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"Password must be at least {PasswordComplexity.MinimumLength} characters.")).WithRuleCode(errorCode, codePrefix, "MinLength")
            .MaximumLength(PasswordComplexity.MaximumLength).WithMessage(string.Create(CultureInfo.InvariantCulture, $"Password cannot be longer than {PasswordComplexity.MaximumLength} characters.")).WithRuleCode(errorCode, codePrefix, "MaxLength")
            .Matches(PasswordComplexity.Uppercase).WithMessage("Password must contain at least one uppercase letter.").WithRuleCode(errorCode, codePrefix, "Uppercase")
            .Matches(PasswordComplexity.Lowercase).WithMessage("Password must contain at least one lowercase letter.").WithRuleCode(errorCode, codePrefix, "Lowercase")
            .Matches(PasswordComplexity.Digit).WithMessage("Password must contain at least one digit.").WithRuleCode(errorCode, codePrefix, "Digit")
            .Matches(PasswordComplexity.SpecialCharacter).WithMessage("Password must contain at least one special character.").WithRuleCode(errorCode, codePrefix, "SpecialCharacter");
    }
}
