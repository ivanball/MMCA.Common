namespace MMCA.Common.Shared.Abstractions;

/// <summary>
/// Immutable error value carried by <see cref="Result"/> and <see cref="Result{T}"/>.
/// Each error has a machine-readable <see cref="Code"/>, a human-readable <see cref="Message"/>,
/// and an <see cref="ErrorType"/> that determines the HTTP status code when the error
/// reaches <c>ApiControllerBase</c>. Factory methods enforce the correct <see cref="ErrorType"/>
/// so callers never need to specify it manually.
/// </summary>
/// <param name="Code">Machine-readable error code (e.g. "Order.NotFound"). Used for programmatic error handling.</param>
/// <param name="Message">Human-readable description suitable for API consumers.</param>
/// <param name="Type">Error classification that drives HTTP status code mapping.</param>
/// <param name="Source">Optional origin context, typically the method or operation that produced the error.</param>
/// <param name="Target">Optional target context, typically the field or entity the error relates to.</param>
public record Error(
    string Code,
    string Message,
    ErrorType Type,
    string? Source = null,
    string? Target = null)
{
    /// <summary>Generic not-found error for use when a specific entity error code is unnecessary.</summary>
    public static readonly Error NotFound = NotFoundError("Error.NotFound", "Entity not found");

    /// <summary>Conflict error indicating the target entity was already soft-deleted.</summary>
    public static readonly Error AlreadyDeleted = Conflict("Error.AlreadyDeleted", "The entity has already been deleted");

    /// <summary>Validation error for an unrecognized or unsupported entity field name (e.g. in field projection or sorting).</summary>
    public static readonly Error InvalidEntityField = Validation("Error.InvalidEntityField", "The provided entity field isn't valid");

    /// <summary>
    /// Gets how long the caller should wait before trying again, when the producer knows it: set on a
    /// <see cref="ErrorType.TooManyRequests"/> error (a sign-in lockout, for one) or an
    /// <see cref="ErrorType.Unavailable"/> error (a dependency that said when it will be back) with
    /// <c>with { RetryAfter = ... }</c>. <c>ApiControllerBase.HandleFailure</c> answers it as the
    /// <c>Retry-After</c> header of a 429 or a 503. <see langword="null"/> (the default) sends no header.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Creates a <see cref="ErrorType.Validation"/> error for input/request validation failures.</summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.Validation"/>.</returns>
    public static Error Validation(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.Validation, source, target);

    /// <summary>Creates an <see cref="ErrorType.Invariant"/> error for domain business rule violations.</summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.Invariant"/>.</returns>
    public static Error Invariant(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.Invariant, source, target);

    /// <summary>Creates a <see cref="ErrorType.NotFound"/> error for missing entities.</summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.NotFound"/>.</returns>
    public static Error NotFoundError(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.NotFound, source, target);

    /// <summary>Creates a <see cref="ErrorType.Conflict"/> error for state conflicts (e.g. duplicates, already deleted).</summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.Conflict"/>.</returns>
    public static Error Conflict(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.Conflict, source, target);

    /// <summary>Creates an <see cref="ErrorType.Unauthorized"/> error when the caller is not authenticated.</summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.Unauthorized"/>.</returns>
    public static Error Unauthorized(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.Unauthorized, source, target);

    /// <summary>Creates a <see cref="ErrorType.Forbidden"/> error when the caller lacks permission.</summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.Forbidden"/>.</returns>
    public static Error Forbidden(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.Forbidden, source, target);

    /// <summary>Creates an <see cref="ErrorType.UnprocessableEntity"/> error for semantically invalid requests (e.g. immutable field changes).</summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.UnprocessableEntity"/>.</returns>
    public static Error UnprocessableEntity(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.UnprocessableEntity, source, target);

    /// <summary>
    /// Creates a <see cref="ErrorType.TooManyRequests"/> error when the caller is temporarily refused
    /// for making too many attempts (HTTP 429), such as a login or password-change lockout.
    /// </summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.TooManyRequests"/>.</returns>
    public static Error TooManyRequests(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.TooManyRequests, source, target);

    /// <summary>
    /// Creates an <see cref="ErrorType.Unavailable"/> error when a dependency failed or did not
    /// answer in time (HTTP 503): the request was fine and retrying later can succeed. Set
    /// <see cref="RetryAfter"/> when the wait is known.
    /// </summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.Unavailable"/>.</returns>
    public static Error Unavailable(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.Unavailable, source, target);

    /// <summary>
    /// Creates an <see cref="ErrorType.Unexpected"/> error for a genuine server-side fault
    /// (HTTP 500). Use it only when the caller cannot fix the request and retrying will not cure
    /// it: a misconfigured host, an unreachable branch, or a corrupt state. A dependency that failed
    /// or timed out belongs on <see cref="Unavailable"/>; business rule violations belong on
    /// <see cref="Invariant"/> or <see cref="Validation"/>.
    /// </summary>
    /// <param name="code">Machine-readable error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="source">Optional origin context.</param>
    /// <param name="target">Optional target field or entity.</param>
    /// <returns>A new <see cref="Error"/> with <see cref="ErrorType.Unexpected"/>.</returns>
    public static Error Unexpected(string code, string message, string? source = null, string? target = null) =>
        new(code, message, ErrorType.Unexpected, source, target);

    /// <summary>Returns a copy of this error with the specified <paramref name="source"/>.</summary>
    /// <param name="source">The origin context to attach.</param>
    /// <returns>A new <see cref="Error"/> with the updated <see cref="Source"/>.</returns>
    public Error WithSource(string source) =>
        this with { Source = source };

    /// <summary>Returns a copy of this error with the specified <paramref name="target"/>.</summary>
    /// <param name="target">The target field or entity to attach.</param>
    /// <returns>A new <see cref="Error"/> with the updated <see cref="Target"/>.</returns>
    public Error WithTarget(string target) =>
        this with { Target = target };

    /// <summary>
    /// Returns a copy of this error with the specified <paramref name="source"/> and a
    /// <see cref="Target"/> of <typeparamref name="TTarget"/>'s simple type name, the same result as
    /// chaining <see cref="WithSource"/> and <see cref="WithTarget"/> with <c>typeof(TTarget).Name</c>.
    /// </summary>
    /// <typeparam name="TTarget">The entity or type the error relates to; only its simple name is used.</typeparam>
    /// <param name="source">The origin context to attach.</param>
    /// <returns>A new <see cref="Error"/> with the updated <see cref="Source"/> and <see cref="Target"/>.</returns>
    public Error For<TTarget>(string source) =>
        this with { Source = source, Target = typeof(TTarget).Name };
}
