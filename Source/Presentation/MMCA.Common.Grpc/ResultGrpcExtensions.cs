using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Grpc.Core;
using MMCA.Common.Grpc.Exceptions;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Grpc;

/// <summary>
/// Extensions that bridge the <see cref="Result"/>/<see cref="Result{T}"/> pattern with the
/// gRPC transport layer. The mapping mirrors the HTTP error mapping used by
/// <c>ApiControllerBase.HandleFailure</c> in <c>MMCA.Common.API</c>:
/// <list type="bullet">
///   <item><see cref="ErrorType.Validation"/>, <see cref="ErrorType.Invariant"/> → <see cref="StatusCode.InvalidArgument"/></item>
///   <item><see cref="ErrorType.NotFound"/> → <see cref="StatusCode.NotFound"/></item>
///   <item><see cref="ErrorType.Conflict"/> → <see cref="StatusCode.Aborted"/></item>
///   <item><see cref="ErrorType.Unauthorized"/> → <see cref="StatusCode.Unauthenticated"/></item>
///   <item><see cref="ErrorType.Forbidden"/> → <see cref="StatusCode.PermissionDenied"/></item>
///   <item><see cref="ErrorType.UnprocessableEntity"/> → <see cref="StatusCode.FailedPrecondition"/></item>
///   <item><see cref="ErrorType.Unexpected"/> → <see cref="StatusCode.Internal"/></item>
///   <item><see cref="ErrorType.TooManyRequests"/> → <see cref="StatusCode.ResourceExhausted"/></item>
///   <item><see cref="ErrorType.Unavailable"/> -&gt; <see cref="StatusCode.Unavailable"/></item>
/// </list>
/// Decoding reverses the table through the structured trailers; a transport fault that carries none
/// decodes as <see cref="ErrorType.Unexpected"/> for Unauthenticated, PermissionDenied and Unimplemented
/// (a fault in this service) and as <see cref="ErrorType.Unavailable"/> for every other status.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with multiple extension(T) blocks in one static class, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static class ResultGrpcExtensions
{
    /// <summary>
    /// Immutable mapping from domain error types to gRPC status codes. Mirrors
    /// <c>ErrorHttpMapping.ErrorTypeToStatusCode</c> in <c>MMCA.Common.API</c>.
    /// </summary>
    private static readonly FrozenDictionary<ErrorType, StatusCode> ErrorTypeToStatusCode =
        new Dictionary<ErrorType, StatusCode>
        {
            [ErrorType.Validation] = StatusCode.InvalidArgument,
            [ErrorType.Invariant] = StatusCode.InvalidArgument,
            [ErrorType.NotFound] = StatusCode.NotFound,
            [ErrorType.Conflict] = StatusCode.Aborted,
            [ErrorType.Unauthorized] = StatusCode.Unauthenticated,
            [ErrorType.Forbidden] = StatusCode.PermissionDenied,
            [ErrorType.UnprocessableEntity] = StatusCode.FailedPrecondition,
            [ErrorType.Unexpected] = StatusCode.Internal,
            [ErrorType.TooManyRequests] = StatusCode.ResourceExhausted,
            [ErrorType.Unavailable] = StatusCode.Unavailable,
        }.ToFrozenDictionary();

    extension(ErrorType errorType)
    {
        /// <summary>
        /// Resolves the gRPC <see cref="StatusCode"/> for the given <see cref="ErrorType"/>,
        /// falling back to <see cref="StatusCode.InvalidArgument"/> if no explicit mapping exists.
        /// </summary>
        /// <returns>The corresponding gRPC status code.</returns>
        public StatusCode ToGrpcStatusCode() =>
            ErrorTypeToStatusCode.GetValueOrDefault(errorType, StatusCode.InvalidArgument);
    }

    extension(Result result)
    {
        /// <summary>
        /// Throws a <see cref="ResultFailureException"/> if the result is a failure, allowing
        /// gRPC service implementations to surface domain errors with a single guard clause.
        /// The <c>GrpcResultExceptionInterceptor</c> server interceptor will translate the
        /// exception into an <see cref="RpcException"/> with the right status code.
        /// </summary>
        /// <exception cref="ResultFailureException">Thrown when the result is a failure.</exception>
        public void ThrowIfFailure()
        {
            ArgumentNullException.ThrowIfNull(result);
            if (result.IsFailure)
            {
                throw new ResultFailureException(result.Errors);
            }
        }
    }

    extension(IReadOnlyList<Error> errors)
    {
        /// <summary>
        /// Builds an <see cref="RpcException"/> from a list of <see cref="Error"/> instances.
        /// The <b>most severe</b> error's <see cref="Error.Type"/> determines the status code
        /// (<see cref="ErrorTypeSeverity"/>, the same ranking the HTTP edge uses), so an aggregate
        /// built by <see cref="Result.Combine"/> cannot be downgraded by error ordering: an
        /// <see cref="ErrorType.Unauthorized"/> travelling behind an <see cref="ErrorType.Validation"/>
        /// still answers <see cref="StatusCode.Unauthenticated"/>. Ties keep the earliest error.
        /// All errors are serialized into the trailers as <c>error-{i}-code</c>,
        /// <c>error-{i}-message</c>, and <c>error-{i}-type</c> entries for consumers that need
        /// structured access to the failure; ranking picks the status only. In the code, message, source
        /// and target values every character outside printable ASCII, and <c>%</c> itself, is written as
        /// percent-encoded UTF-8: gRPC text metadata is printable ASCII only, so an accented character
        /// or a newline written raw would break the trailer at the transport. A value that is already
        /// printable ASCII without <c>%</c> goes on the wire unchanged. The type is an enum name and is
        /// always written as is.
        /// </summary>
        /// <returns>An <see cref="RpcException"/> populated with status, detail, and trailing metadata.</returns>
        public RpcException ToRpcException()
        {
            ArgumentNullException.ThrowIfNull(errors);

            var statusCode = errors.Count > 0
                ? ErrorTypeSeverity.MostSevere(errors).Type.ToGrpcStatusCode()
                : StatusCode.Internal;

            var detail = errors.Count > 0
                ? string.Join("; ", errors.Select(e => $"{e.Code}: {e.Message}"))
                : "Unspecified failure";

            var trailers = new Metadata();
            for (var i = 0; i < errors.Count; i++)
            {
                var error = errors[i];
                trailers.Add(string.Create(CultureInfo.InvariantCulture, $"error-{i}-code"), EscapeTrailerValue(error.Code));
                trailers.Add(string.Create(CultureInfo.InvariantCulture, $"error-{i}-message"), EscapeTrailerValue(error.Message));
                trailers.Add(string.Create(CultureInfo.InvariantCulture, $"error-{i}-type"), error.Type.ToString());
                if (!string.IsNullOrEmpty(error.Source))
                {
                    trailers.Add(string.Create(CultureInfo.InvariantCulture, $"error-{i}-source"), EscapeTrailerValue(error.Source));
                }

                if (!string.IsNullOrEmpty(error.Target))
                {
                    trailers.Add(string.Create(CultureInfo.InvariantCulture, $"error-{i}-target"), EscapeTrailerValue(error.Target));
                }
            }

            return new RpcException(new Status(statusCode, detail), trailers);
        }
    }

    extension(Metadata? trailers)
    {
        /// <summary>
        /// Reconstructs the <see cref="Error"/> list from the <c>error-{i}-*</c> trailers written by
        /// <see cref="ToRpcException"/>, the exact inverse of the encoder. Index-based iteration
        /// starts at zero and stops at the first missing <c>error-{i}-code</c>, matching the
        /// contiguous layout the encoder writes.
        /// <para>
        /// A missing <c>error-{i}-message</c> decodes as the empty string and a missing
        /// <c>error-{i}-source</c>/<c>error-{i}-target</c> as <see langword="null"/>, mirroring the
        /// encoder's decision to omit an empty source or target entirely. Code, message, source and
        /// target are percent-decoded, the inverse of the encoder's escaping. An unrecognized
        /// <c>error-{i}-type</c> falls back to <see cref="ErrorType.Unexpected"/> rather than throwing,
        /// so a newer peer that adds an error type cannot break an older client.
        /// </para>
        /// </summary>
        /// <returns>
        /// The decoded errors, empty when the trailers carry no structured failure (a pure
        /// transport fault such as a reset connection or an exceeded deadline).
        /// </returns>
        public IReadOnlyList<Error> ToErrors()
        {
            if (trailers is null || trailers.Count == 0)
            {
                return [];
            }

            var errors = new List<Error>();
            var index = 0;
            while (true)
            {
                var indexText = index.ToString(CultureInfo.InvariantCulture);
                var code = Unescape(trailers.GetValue($"error-{indexText}-code"));
                if (code is null)
                {
                    break;
                }

                var message = Unescape(trailers.GetValue($"error-{indexText}-message")) ?? string.Empty;
                var typeText = trailers.GetValue($"error-{indexText}-type");
                var source = Unescape(trailers.GetValue($"error-{indexText}-source"));
                var target = Unescape(trailers.GetValue($"error-{indexText}-target"));

                errors.Add(BuildError(ParseErrorType(typeText), code, message, source, target));
                index++;
            }

            return errors;
        }
    }

    extension(RpcException exception)
    {
        /// <summary>
        /// Converts a caught <see cref="RpcException"/> back into a failed <see cref="Result"/>,
        /// closing the round trip opened by <see cref="ToRpcException"/>. The structured
        /// <c>error-{i}-*</c> trailers win when present; a transport-level fault that carries none
        /// degrades to a single error coded <c>Grpc.{StatusCode}</c> with a fixed message (never the RPC detail):
        /// <see cref="ErrorType.Unexpected"/> (HTTP 500) for Unauthenticated, PermissionDenied and
        /// Unimplemented, a fault in this service's credentials or contract, and
        /// <see cref="ErrorType.Unavailable"/> (HTTP 503) for every other status, a peer that failed or
        /// did not answer in time.
        /// The caller's own cancellation is not a failure: a <see cref="StatusCode.Cancelled"/> call
        /// whose <paramref name="cancellationToken"/> is cancelled rethrows as an
        /// <see cref="OperationCanceledException"/>.
        /// </summary>
        /// <param name="cancellationToken">The token the failed call was made with.</param>
        /// <param name="source">
        /// Origin context stamped on the synthesized transport error. Defaults to the calling
        /// member's name.
        /// </param>
        /// <returns>A failed <see cref="Result"/>; never a success.</returns>
        /// <exception cref="OperationCanceledException">The call was cancelled by <paramref name="cancellationToken"/>.</exception>
        public Result ToResult(CancellationToken cancellationToken, [CallerMemberName] string source = "")
        {
            ArgumentNullException.ThrowIfNull(exception);
            return Result.Failure(DecodeFailure(exception, source, cancellationToken));
        }

        /// <summary>
        /// Converts a caught <see cref="RpcException"/> back into a failed <see cref="Result{T}"/>,
        /// closing the round trip opened by <see cref="ToRpcException"/>. The structured
        /// <c>error-{i}-*</c> trailers win when present; a transport-level fault that carries none
        /// degrades to a single error coded <c>Grpc.{StatusCode}</c> with a fixed message (never the RPC detail):
        /// <see cref="ErrorType.Unexpected"/> (HTTP 500) for Unauthenticated, PermissionDenied and
        /// Unimplemented, a fault in this service's credentials or contract, and
        /// <see cref="ErrorType.Unavailable"/> (HTTP 503) for every other status, a peer that failed or
        /// did not answer in time.
        /// The caller's own cancellation is not a failure: a <see cref="StatusCode.Cancelled"/> call
        /// whose <paramref name="cancellationToken"/> is cancelled rethrows as an
        /// <see cref="OperationCanceledException"/>.
        /// </summary>
        /// <typeparam name="T">The value type the failed result stands in for.</typeparam>
        /// <param name="cancellationToken">The token the failed call was made with.</param>
        /// <param name="source">
        /// Origin context stamped on the synthesized transport error. Defaults to the calling
        /// member's name.
        /// </param>
        /// <returns>A failed <see cref="Result{T}"/>; never a success.</returns>
        /// <exception cref="OperationCanceledException">The call was cancelled by <paramref name="cancellationToken"/>.</exception>
        public Result<T> ToResult<T>(CancellationToken cancellationToken, [CallerMemberName] string source = "")
        {
            ArgumentNullException.ThrowIfNull(exception);
            return Result.Failure<T>(DecodeFailure(exception, source, cancellationToken));
        }
    }

    /// <summary>
    /// The shared body of both <c>ToResult</c> overloads: rethrows the caller's own cancellation, then
    /// returns the structured trailer errors, or the synthesized transport error when there are none.
    /// </summary>
    private static IReadOnlyList<Error> DecodeFailure(RpcException exception, string source, CancellationToken cancellationToken)
    {
        if (exception.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(exception.Status.Detail, exception, cancellationToken);
        }

        var errors = exception.Trailers.ToErrors();
        return errors.Count > 0 ? errors : [TransportError(exception, source)];
    }

    /// <summary>
    /// The <see cref="Error"/> factory per <see cref="ErrorType"/>. A lookup table rather than a
    /// switch so adding an error type stays a one-line entry instead of pushing the decoder past
    /// the cyclomatic-complexity ceiling.
    /// </summary>
    private static readonly FrozenDictionary<ErrorType, Func<string, string, string?, string?, Error>> ErrorFactories =
        new Dictionary<ErrorType, Func<string, string, string?, string?, Error>>
        {
            [ErrorType.Validation] = Error.Validation,
            [ErrorType.Invariant] = Error.Invariant,
            [ErrorType.NotFound] = Error.NotFoundError,
            [ErrorType.Conflict] = Error.Conflict,
            [ErrorType.Unauthorized] = Error.Unauthorized,
            [ErrorType.Forbidden] = Error.Forbidden,
            [ErrorType.UnprocessableEntity] = Error.UnprocessableEntity,
            [ErrorType.Unexpected] = Error.Unexpected,
            [ErrorType.TooManyRequests] = Error.TooManyRequests,
            [ErrorType.Unavailable] = Error.Unavailable,
        }.ToFrozenDictionary();

    /// <summary>
    /// Parses the <see cref="ErrorType"/> from the enum-name wire form the encoder writes,
    /// defaulting to <see cref="ErrorType.Unexpected"/> on any mismatch.
    /// </summary>
    private static ErrorType ParseErrorType(string? typeText) =>
        Enum.TryParse<ErrorType>(typeText, ignoreCase: false, out var errorType)
            ? errorType
            : ErrorType.Unexpected;

    /// <summary>
    /// Percent-encodes, as UTF-8, every character a gRPC text trailer cannot carry (anything outside
    /// printable ASCII) plus <c>%</c> itself, so the decoder can tell an escape from a literal.
    /// </summary>
    private static string EscapeTrailerValue(string value)
    {
        if (value.All(IsVerbatimTrailerChar))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length * 3);
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.IsAscii && IsVerbatimTrailerChar((char)rune.Value))
            {
                builder.Append((char)rune.Value);
                continue;
            }

            var written = rune.EncodeToUtf8(utf8);
            for (var i = 0; i < written; i++)
            {
                builder.Append('%').Append(utf8[i].ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private static bool IsVerbatimTrailerChar(char c) => c is >= ' ' and <= '~' and not '%';

    /// <summary>Percent-decodes a trailer value the encoder escaped; <see langword="null"/> stays null.</summary>
    private static string? Unescape(string? value) =>
        value is null ? null : Uri.UnescapeDataString(value);

    /// <summary>Builds an <see cref="Error"/> from the trailer fields via the factory for its type.</summary>
    private static Error BuildError(ErrorType errorType, string code, string message, string? source, string? target) =>
        ErrorFactories.TryGetValue(errorType, out var factory)
            ? factory(code, message, source, target)
            : Error.Unexpected(code, message, source, target);

    /// <summary>
    /// Builds the stand-in error for an <see cref="RpcException"/> that carries no structured
    /// trailers, so a connection reset or an exceeded deadline still reaches the caller as a
    /// <see cref="Result"/> failure rather than an exception.
    /// </summary>
    /// <remarks>
    /// A fault with no trailers never came from the peer's own <see cref="Result"/> (the peer would
    /// have sent them), so it says nothing about the end user's request. Two kinds remain:
    /// <list type="bullet">
    ///   <item><see cref="StatusCode.Unauthenticated"/> (the peer's bearer scheme rejected this
    ///   service's own or forwarded token, an HTTP 401 the client maps),
    ///   <see cref="StatusCode.PermissionDenied"/> (the peer's edge policy refused this service, an HTTP
    ///   403) and <see cref="StatusCode.Unimplemented"/> (this service's contract does not match the
    ///   peer's) are faults in THIS service's credentials, configuration or deployment. Waiting does not
    ///   cure them, so they are <see cref="ErrorType.Unexpected"/> (HTTP 500 at the edge, which the failure
    ///   alerts watch) rather than a transient outage that invites retries and hides the defect.</item>
    ///   <item>Every other status says the peer was down, slow, unreachable or broken, or the client gave
    ///   up on it (an expired deadline, or an open circuit breaker, which the client reports as
    ///   <see cref="StatusCode.Internal"/>). To this service that is a dependency that failed or did not
    ///   answer in time, so it is <see cref="ErrorType.Unavailable"/> (HTTP 503, where retrying later can
    ///   succeed).</item>
    /// </list>
    /// Neither is ever a 400-family type, which reaches clients as a definitive "fix your request".
    /// <para>
    /// The message is fixed text, never <see cref="Status.Detail"/>: the edge writes an error's
    /// message into the Problem Details a browser receives, and a transport detail is diagnostic text
    /// (an exception chain naming internal hosts and ports), while a page shows the message of any
    /// non-<see cref="ErrorType.Unexpected"/> error to the user. The status stays in the code
    /// (<c>Grpc.{StatusCode}</c>) and the detail stays on the client call's trace span.
    /// </para>
    /// </remarks>
    private static Error TransportError(RpcException exception, string source) =>
        exception.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied or StatusCode.Unimplemented
            ? Error.Unexpected(
                code: $"Grpc.{exception.StatusCode}",
                message: TransportRejectedMessage,
                source: source)
            : Error.Unavailable(
                code: $"Grpc.{exception.StatusCode}",
                message: TransportUnavailableMessage,
                source: source);

    /// <summary>The message of a no-trailers fault classified <see cref="ErrorType.Unavailable"/>.</summary>
    internal const string TransportUnavailableMessage = "A service this request depends on is temporarily unavailable. Try again shortly.";

    /// <summary>The message of a no-trailers fault classified <see cref="ErrorType.Unexpected"/>.</summary>
    internal const string TransportRejectedMessage = "A service this request depends on rejected the call.";
}
