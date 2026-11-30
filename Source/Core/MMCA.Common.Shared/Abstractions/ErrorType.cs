using System.Diagnostics.CodeAnalysis;

namespace MMCA.Common.Shared.Abstractions;

/// <summary>
/// Classifies domain errors into categories that map directly to HTTP status codes
/// via <c>ApiControllerBase</c>. When a <see cref="Result"/> carries several errors
/// (typically from <see cref="Result.Combine"/>), the response status code is the one
/// belonging to the highest-ranked category present, so an aggregate can never be
/// downgraded by the ordering of its errors.
/// </summary>
/// <remarks>
/// There is no "unclassified" member: every error names a meaning.
/// <see cref="Validation"/>, <see cref="Invariant"/> or <see cref="UnprocessableEntity"/> when the
/// caller can fix the request, <see cref="Unavailable"/> when retrying later can succeed, and
/// <see cref="Unexpected"/> when neither holds. The numeric values are pinned explicitly so an
/// in-process or persisted value never moves; 7 is retired (it was the removed <c>Failure</c>) and
/// must not be reused. The wire forms (HTTP Problem Details, gRPC trailers) carry the member name.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1027:Mark enums with FlagsAttribute",
    Justification = "A category, never a combination: the values are pinned and 7 is retired, which is what makes the sequence look like bit flags.")]
public enum ErrorType
{
    /// <summary>Input/request validation failure (HTTP 400).</summary>
    Validation = 0,

    /// <summary>Domain invariant violation — a business rule was broken (HTTP 400).</summary>
    Invariant = 1,

    /// <summary>Requested entity does not exist (HTTP 404).</summary>
    NotFound = 2,

    /// <summary>Operation conflicts with current state, e.g. duplicate or already deleted (HTTP 409).</summary>
    Conflict = 3,

    /// <summary>Caller is not authenticated (HTTP 401).</summary>
    Unauthorized = 4,

    /// <summary>Caller is authenticated but lacks permission (HTTP 403).</summary>
    Forbidden = 5,

    /// <summary>Request is well-formed but semantically invalid — e.g. immutable field change attempt (HTTP 422).</summary>
    UnprocessableEntity = 6,

    /// <summary>
    /// Genuine server-side fault: the request was well-formed and permitted, but the server
    /// could not complete it (HTTP 500). Reserve this for faults the caller cannot fix by
    /// changing the request and that retrying will not cure (a misconfigured host, an unreachable
    /// branch, a corrupt state), and never for business rule violations.
    /// </summary>
    Unexpected = 8,

    /// <summary>
    /// The caller is temporarily refused because it has made too many attempts, e.g. a login or
    /// password-change lockout (HTTP 429). Retrying later, not changing the request, is the fix.
    /// </summary>
    TooManyRequests = 9,

    /// <summary>
    /// A dependency the server relies on failed or did not answer in time: a storage or push
    /// provider, a remote service, a request budget that expired (HTTP 503). The request was fine
    /// and retrying later can succeed. A producer that knows how long to wait sets
    /// <see cref="Error.RetryAfter"/>, which the HTTP edge sends as <c>Retry-After</c>.
    /// </summary>
    Unavailable = 10,
}
