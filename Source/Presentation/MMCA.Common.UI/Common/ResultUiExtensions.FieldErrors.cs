using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.UI.Common;

/// <content>The part that puts a refusal beside the form field it is about.</content>
public static partial class ResultUiExtensions
{
    /// <summary>
    /// The failure's messages that belong to one form field, joined by a space: what the field shows
    /// under itself after the API refused the form. <see langword="null"/> when there is none, for a
    /// success too.
    /// </summary>
    /// <remarks>
    /// An error belongs to the field when it is an <see cref="ErrorType.Validation"/>,
    /// <see cref="ErrorType.Invariant"/> or <see cref="ErrorType.Conflict"/> error and the last dotted
    /// part of its <see cref="Error.Target"/> is the field's name, ignoring case: a validator names the
    /// property path (<c>Request.Name</c>), an invariant its parameter (<c>name</c>). Blank messages are
    /// left out and the rest are distinct, in the order the API sent them.
    /// <para>
    /// A value somebody else already took is a conflict that names its field, also when the request
    /// carried an <c>If-Match</c> header and the answer is therefore 412. The conflict of a stale version
    /// (409 or 412) names no field, so it never appears here: it stays with
    /// <see cref="HasErrorType"/> and <see cref="LocalizedErrorMessage"/>.
    /// </para>
    /// </remarks>
    /// <param name="result">The result to read.</param>
    /// <param name="field">The field's name, typically <c>nameof(ProductDTO.Name)</c>.</param>
    /// <param name="localizer">
    /// Resolves each message as a resource key, passing unknown keys through verbatim.
    /// <see langword="null"/> leaves every message verbatim.
    /// </param>
    /// <returns>The composed message, or <see langword="null"/> when no error belongs to the field.</returns>
    /// <example>
    /// <code>
    /// _nameError = result.FieldErrorMessage(nameof(ProductDTO.Name), L);
    /// </code>
    /// </example>
    public static string? FieldErrorMessage(this Result result, string field, IStringLocalizer? localizer = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);

        if (result.IsSuccess)
        {
            return null;
        }

        string[] messages = [.. result.Errors
            .Where(error => BelongsToField(error, field))
            .Select(error => LocalizeError(error, localizer))
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct(StringComparer.Ordinal)];

        return messages.Length == 0 ? null : string.Join(" ", messages);
    }

    private static bool BelongsToField(Error error, string field) =>
        error.Type is ErrorType.Validation or ErrorType.Invariant or ErrorType.Conflict
        && error.Target is { } target
        && target.AsSpan(target.AsSpan().LastIndexOf('.') + 1).Equals(field, StringComparison.OrdinalIgnoreCase);
}
