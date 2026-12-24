using System.Net;
using System.Net.Http.Headers;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.Shared.Resilience;
using MMCA.Common.UI.Services.Auth.Tokens;
using Polly;
using Polly.Retry;

namespace MMCA.Common.UI.Services.Api;

/// <summary>
/// Shared base class for HTTP services that need authenticated API calls.
/// Provides a Polly retry policy (exponential backoff with jitter, 3 retries on transient
/// failures), a helper to create an <see cref="HttpClient"/> with the JWT Bearer token from
/// the circuit-scoped <see cref="ITokenStorageService"/>, and the central dispatch
/// (<see cref="SendRequestAsync{T}"/> and its body-less overload) that runs a call through that
/// policy with an optional <c>Idempotency-Key</c> and <c>If-Match</c> held across every attempt and
/// returns the outcome as a <see cref="Result"/>, so a non-CRUD service needs no copy of it.
/// </summary>
public abstract class AuthenticatedServiceBase(
    IHttpClientFactory httpClientFactory,
    ITokenStorageService tokenStorageService)
{
    /// <summary>
    /// Polly retry policy: 3 retries on <see cref="HttpRequestException"/> or a retryable response
    /// status (see <c>IsRetryableResponse</c>), with exponential backoff (0.5s, 1s, 2s) plus up to
    /// 250 ms of random jitter so a fleet of clients does not re-converge on the same instant. The
    /// schedule is short on purpose: a read that fails fast (a refused connection or a retryable
    /// status) spends at most about 4.25 seconds (3.5 s of backoff plus up to 250 ms of jitter per
    /// retry) waiting between attempts before it surfaces. That bound
    /// covers only the waits: a backend that accepts the request and then hangs is cut off by the
    /// client's own timeout (<see cref="HttpResilienceDefaults.TotalRequestTimeout"/>, 90 seconds,
    /// set where the API client is registered), and the resulting cancellation is not retried. A 429
    /// that names a <c>Retry-After</c> is waited out for exactly that long instead (so that bound does
    /// not apply to it: each such retry can wait up to the cap), and is not retried
    /// at all when it asks for more than <see cref="HttpResilienceDefaults.MaxRetryAfterWait"/>.
    /// Every retried response is disposed; the caller owns the final one. A POST or PATCH response is
    /// retried only when its request carried an <c>Idempotency-Key</c> (see <c>IsReplaySafe</c>).
    /// </summary>
    protected static readonly AsyncRetryPolicy<HttpResponseMessage> RetryPolicy = BuildRetryPolicy(DefaultBackoff);

    private const string ApiClientName = "APIClient";

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    private readonly ITokenStorageService _tokenStorageService = tokenStorageService ?? throw new ArgumentNullException(nameof(tokenStorageService));

    /// <summary>
    /// <see cref="RetryPolicy"/> for <see cref="IdempotentReadRetry"/>, which reuses this exact
    /// instance without inheriting from this class.
    /// </summary>
    internal static AsyncRetryPolicy<HttpResponseMessage> SharedRetryPolicy => RetryPolicy;

    /// <summary>
    /// Creates a fresh idempotency key for one logical write operation.
    /// </summary>
    /// <remarks>
    /// The value is generated ONCE per logical operation and then reused across every retry
    /// attempt of that operation. That reuse is the whole point: the server-side idempotency
    /// filter keys its cached response off this value, so a retried create collapses into a single
    /// execution plus a replayed response. Generating a new key per attempt would defeat the
    /// dedup entirely and let a retry create a duplicate record.
    /// </remarks>
    /// <returns>A new key: a GUID in compact ("N") form.</returns>
    protected static string NewIdempotencyKey() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// Creates an HttpClient with the JWT Bearer token applied from the circuit-scoped
    /// <see cref="ITokenStorageService"/>. <c>IHttpClientFactory</c> creates the
    /// <see cref="Auth.AuthDelegatingHandler"/> in a separate DI scope, so the token is read here, from
    /// the storage this service was given, rather than left to the handler's own storage.
    /// </summary>
    protected async Task<HttpClient> CreateAuthenticatedClientAsync()
    {
        var httpClient = _httpClientFactory.CreateClient(ApiClientName);

        try
        {
            var token = await _tokenStorageService.GetAccessTokenAsync();
            if (!string.IsNullOrWhiteSpace(token))
            {
                httpClient.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", token);

                // The handler in this client's pipeline holds a different storage instance (its own
                // DI scope), so it is told which instance this bearer came from: a 401 to it must
                // reach the storage the component's auth state listens to.
                Auth.AuthDelegatingHandler.TrackTokenOwner(token, _tokenStorageService);
            }
        }
        catch (InvalidOperationException)
        {
            // JS interop not available during SSR prerender: proceed without token
        }

        return httpClient;
    }

    /// <summary>
    /// Gets a value indicating whether the storage this service attaches its bearer from renews a token
    /// the API refused (<see cref="ISessionAwareTokenStorage"/>). When it does, the
    /// <see cref="Auth.AuthDelegatingHandler"/> in the client's pipeline has already made the ONE renewal a
    /// 401 earns, on that storage, before the 401 reaches the caller; a caller replaying the request reads
    /// the renewed token (<see cref="ReadRenewedAccessTokenAsync"/>) instead of refreshing a second time.
    /// </summary>
    protected bool StorageRenewsRejectedTokens => _tokenStorageService is ISessionAwareTokenStorage;

    /// <summary>
    /// Reads the token the storage holds after the API refused <paramref name="rejectedToken"/> and the
    /// handler's renewal ran (see <see cref="StorageRenewsRejectedTokens"/>).
    /// </summary>
    /// <param name="rejectedToken">The bearer the refused request carried, or <see langword="null"/> when it carried none.</param>
    /// <returns>
    /// The renewed token, or <see langword="null"/> when there is nothing to replay with: no bearer was
    /// sent, the refused renewal ended the session, or the storage still holds the refused token.
    /// </returns>
    protected async Task<string?> ReadRenewedAccessTokenAsync(string? rejectedToken)
    {
        if (rejectedToken is null)
        {
            return null;
        }

        var current = await _tokenStorageService.GetAccessTokenAsync();
        return string.IsNullOrWhiteSpace(current) || string.Equals(current, rejectedToken, StringComparison.Ordinal)
            ? null
            : current;
    }

    /// <summary>
    /// Creates an APIClient carrying an explicit bearer token rather than the one currently held by
    /// <see cref="Auth.Tokens.ITokenStorageService"/>. Used to replay a request the API answered
    /// <c>401 Unauthorized</c> with a token acquired straight from
    /// <see cref="Auth.Tokens.ITokenRefresher"/>: the stored token still looks fresh by the client clock,
    /// so re-reading storage would just resend the token the server has already rejected.
    /// </summary>
    /// <param name="accessToken">The freshly acquired access token.</param>
    protected HttpClient CreateClientWithToken(string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var httpClient = _httpClientFactory.CreateClient(ApiClientName);
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return httpClient;
    }

    /// <summary>
    /// Central HTTP dispatch for a call that returns a body: executes the action through the Polly
    /// retry pipeline, then reads the response back into a <see cref="Result{T}"/> through
    /// <see cref="ProblemDetailsResultReader"/>.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the response body into.</typeparam>
    /// <param name="httpAction">Lambda that performs the actual HTTP call.</param>
    /// <param name="cancellationToken">Cancellation token; caller cancellation still propagates as an exception.</param>
    /// <param name="idempotencyKey">
    /// Optional idempotency key sent as the <c>Idempotency-Key</c> header (see
    /// <see cref="AuthenticatedServiceBase.NewIdempotencyKey"/>). Supply one for non-idempotent
    /// writes (creates, and updates so a replayed attempt is answered from the stored outcome); leave
    /// <see langword="null"/> for reads and naturally idempotent writes.
    /// </param>
    /// <param name="ifMatch">
    /// Optional entity tag sent as the <c>If-Match</c> header, stating the version the write is
    /// conditional on (see <see cref="ConcurrencyETag"/>). Required by every endpoint the framework
    /// guards with <c>[SupportsIfMatch]</c>.
    /// </param>
    /// <returns>
    /// The deserialized value, or a failure. A 2xx with no body fails with
    /// <see cref="ProblemDetailsResultReader.EmptyResponseCode"/>: use the non-generic overload for
    /// endpoints that legitimately answer without one.
    /// </returns>
    protected Task<Result<T>> SendRequestAsync<T>(
        Func<HttpClient, Task<HttpResponseMessage>> httpAction,
        CancellationToken cancellationToken,
        string? idempotencyKey = null,
        string? ifMatch = null)
    {
        ArgumentNullException.ThrowIfNull(httpAction);

        return HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                // The client stays alive across the read: HttpClient buffers the body before the send
                // task completes, but keeping it in scope means that is a property, not a dependency.
                using var httpClient = await CreateRequestClientAsync(idempotencyKey, ifMatch);
                using var response = await RetryPolicy.ExecuteAsync(_ => httpAction(httpClient), cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync<T>(response, cancellationToken: cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Central HTTP dispatch for a call with no response body (a PUT or DELETE answering 204):
    /// executes the action through the Polly retry pipeline, then classifies the response through
    /// <see cref="ProblemDetailsResultReader"/>.
    /// </summary>
    /// <param name="httpAction">Lambda that performs the actual HTTP call.</param>
    /// <param name="cancellationToken">Cancellation token; caller cancellation still propagates as an exception.</param>
    /// <param name="idempotencyKey">Optional <c>Idempotency-Key</c> header value.</param>
    /// <param name="ifMatch">Optional <c>If-Match</c> entity tag stating the version the write is conditional on.</param>
    /// <returns>Success for any 2xx, otherwise the errors the response described.</returns>
    protected Task<Result> SendRequestAsync(
        Func<HttpClient, Task<HttpResponseMessage>> httpAction,
        CancellationToken cancellationToken,
        string? idempotencyKey = null,
        string? ifMatch = null)
    {
        ArgumentNullException.ThrowIfNull(httpAction);

        return HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateRequestClientAsync(idempotencyKey, ifMatch);
                using var response = await RetryPolicy.ExecuteAsync(_ => httpAction(httpClient), cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync(response, cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// Builds the authenticated client for one logical operation, carrying the idempotency key and
    /// the conditional-write precondition when the operation needs them. Create it once per logical
    /// operation and send every retry attempt through it, so each attempt carries the same headers;
    /// <see cref="SendRequestAsync{T}"/> does exactly that, so call this directly only for a dispatch
    /// it cannot express (a streamed or multipart body read by hand, say).
    /// </summary>
    /// <param name="idempotencyKey">
    /// Optional <c>Idempotency-Key</c> header value (see <see cref="NewIdempotencyKey"/>), minted once
    /// per logical operation.
    /// </param>
    /// <param name="ifMatch">Optional <c>If-Match</c> entity tag stating the version the write is conditional on.</param>
    /// <returns>The authenticated client; the caller disposes it.</returns>
    protected async Task<HttpClient> CreateRequestClientAsync(string? idempotencyKey = null, string? ifMatch = null)
    {
        var httpClient = await CreateAuthenticatedClientAsync();

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            // This client is created once per logical operation and then serves EVERY retry attempt
            // made by the policy, so a default header set here rides along on each attempt with the
            // same value. That is exactly the property the server needs: the same key across
            // attempts means duplicate arrivals dedup instead of creating extra records.
            httpClient.DefaultRequestHeaders.Add(IdempotencyHeaders.IdempotencyKey, idempotencyKey);
        }

        if (!string.IsNullOrWhiteSpace(ifMatch))
        {
            // Same reasoning as the idempotency key: every retry states the same precondition, so a
            // write that lost the race fails the precondition on each attempt instead of succeeding
            // on a later one against a version the caller never saw. When the first attempt landed
            // and only its response was lost, the idempotency key UpdateAsync sends beside this header
            // lets the server replay the stored outcome instead of re-checking the precondition
            // against the version that attempt just wrote.
            httpClient.DefaultRequestHeaders.Add(ConcurrencyETag.IfMatchHeaderName, ifMatch);
        }

        return httpClient;
    }

    /// <summary>
    /// Decides whether a response is worth another attempt: server-side failures (5xx) except the
    /// two that are permanent verdicts about the request itself, plus the two explicit
    /// "come back later" codes, a 409 marked <see cref="IdempotentRequestInFlight"/> included (any other is final).
    /// </summary>
    /// <remarks>
    /// 501 (Not Implemented) and 505 (HTTP Version Not Supported) are permanent: the endpoint or
    /// protocol will not start working within the retry window, so retrying only burns the budget
    /// and delays the error the caller needs to see. 408 (Request Timeout) and 429 (Too Many
    /// Requests) are the server explicitly inviting a later attempt, which the backoff supplies.
    /// A 429 whose <c>Retry-After</c> asks for longer than
    /// <see cref="HttpResilienceDefaults.MaxRetryAfterWait"/> is the exception: the rate-limit window
    /// will not reset within any wait worth holding the user for, so the refusal surfaces at once.
    /// <para>
    /// A 500 marked as a commit with an unknown outcome (<see cref="CommitOutcomeUnknown"/>) is never
    /// retried, whatever the request: the write may already be durable, and the server stores no
    /// idempotency record for a non-2xx, so a resend under the same key would run it again.
    /// </para>
    /// </remarks>
    private static bool IsRetryableResponse(HttpResponseMessage response, TimeProvider timeProvider)
    {
        if (response.StatusCode is HttpStatusCode.NotImplemented or HttpStatusCode.HttpVersionNotSupported)
        {
            return false;
        }

        if (CommitOutcomeUnknown.Is(response))
        {
            return false;
        }

        if (RetryAfterHeader.ExceedsRetryBudget(response, timeProvider))
        {
            return false;
        }

        if (!IsReplaySafe(response.RequestMessage))
        {
            return false;
        }

        return (int)response.StatusCode >= 500
            || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || IdempotentRequestInFlight.Is(response);
    }

    /// <summary>
    /// Decides whether re-sending <paramref name="request"/> is safe. GET, HEAD, PUT, DELETE and the
    /// other idempotent verbs are; a POST or PATCH is only when it carries an <c>Idempotency-Key</c>,
    /// which an <c>[Idempotent]</c> endpoint deduplicates on (the framework's creates and push sends
    /// always send one). Without a key a retried POST is a second request: a failed attempt may still
    /// have run server-side, and a retry can hit a rate limit and replace the server's real failure
    /// with a 429. An unknown request (none attached to the response) keeps the retry.
    /// </summary>
    /// <param name="request">The request the response answered, when known.</param>
    /// <returns><see langword="true"/> when the request may be sent again.</returns>
    internal static bool IsReplaySafe(HttpRequestMessage? request)
    {
        if (request is null)
        {
            return true;
        }

        if (request.Method != HttpMethod.Post && request.Method != HttpMethod.Patch)
        {
            return true;
        }

        return request.Headers.TryGetValues(IdempotencyHeaders.IdempotencyKey, out var keys)
            && keys.Any(key => !string.IsNullOrWhiteSpace(key));
    }

    /// <summary>
    /// <see cref="Exception.Data"/> key under which the API client pipeline records whether the
    /// request that failed with an <see cref="HttpRequestException"/> may be sent again (see
    /// <see cref="MarkReplaySafety"/>). The exception arm of the retry policy sees no response, so this
    /// is how it learns the request's method and <c>Idempotency-Key</c>.
    /// </summary>
    internal const string ReplaySafeDataKey = "MMCA.Common.UI.ReplaySafe";

    /// <summary>
    /// Records on <paramref name="exception"/> whether <paramref name="request"/> may be sent again.
    /// Called by <see cref="Auth.AuthDelegatingHandler"/>, the outermost of the handlers <c>AddUIShared</c>
    /// adds to the API client (on a host that calls <c>AddServiceDefaults</c>, the service-discovery
    /// handler from <c>ConfigureHttpClientDefaults</c> wraps it, and so does the standard resilience
    /// handler unless the host removes it, as <c>AddMmcaBlazorWebHost</c> does).
    /// </summary>
    /// <param name="exception">The transport failure the request ended in.</param>
    /// <param name="request">The request that failed.</param>
    internal static void MarkReplaySafety(HttpRequestException exception, HttpRequestMessage request) =>
        exception.Data[ReplaySafeDataKey] = IsReplaySafe(request);

    /// <summary>
    /// Decides whether a transport failure is worth another attempt (L185). A request marked not
    /// replay-safe (a POST or PATCH without an <c>Idempotency-Key</c>) is retried only when it failed
    /// BEFORE it was sent: name resolution, the TCP connect, or the TLS handshake, the same rule the
    /// gRPC client applies. Any later failure (the response ended, a protocol error, a reset reported
    /// as Unknown) may have reached the handler, and a resend could run the write twice. Everything
    /// else, including an exception no pipeline marked, keeps today's retry.
    /// </summary>
    private static bool IsRetryableException(HttpRequestException exception) =>
        exception.Data[ReplaySafeDataKey] is not false
        || exception.HttpRequestError is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError;

#pragma warning disable CA5394 // Random only spaces retry attempts apart (jitter); it feeds no security, token, key or cryptographic decision, so a pseudorandom generator is the correct tool here.

    /// <summary>
    /// The shipped backoff: 0.5s, 1s, 2s for retries 1, 2 and 3, plus up to 250 ms of jitter.
    /// Internal so a test can pin the schedule.
    /// </summary>
    /// <param name="attempt">The 1-based retry attempt.</param>
    /// <returns>How long to wait before the next attempt.</returns>
    internal static TimeSpan DefaultBackoff(int attempt) =>
        TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt - 1))
            + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 250));
#pragma warning restore CA5394

    /// <summary>
    /// The wait before retry <paramref name="attempt"/>: the delay a 429's <c>Retry-After</c> names
    /// (the retry predicate has already refused one over <see cref="HttpResilienceDefaults.MaxRetryAfterWait"/>),
    /// otherwise <paramref name="backoff"/>. Only a 429 is read, so a 5xx keeps the backoff.
    /// </summary>
    /// <param name="attempt">The 1-based retry attempt.</param>
    /// <param name="response">The response being retried, or <see langword="null"/> for a transport failure.</param>
    /// <param name="backoff">The backoff for a response that names no delay.</param>
    /// <param name="timeProvider">The clock a date-form <c>Retry-After</c> is measured against.</param>
    /// <returns>How long to wait before the next attempt.</returns>
    internal static TimeSpan RetryDelay(
        int attempt,
        HttpResponseMessage? response,
        Func<int, TimeSpan> backoff,
        TimeProvider timeProvider) =>
        response is { StatusCode: HttpStatusCode.TooManyRequests }
            && RetryAfterHeader.TryGetDelay(response, timeProvider, out var retryAfter)
                ? retryAfter
                : backoff(attempt);

    /// <summary>
    /// Builds the retry policy. Internal and backoff-injectable so a test can exercise the disposal
    /// contract below without waiting out the real delays.
    /// </summary>
    /// <remarks>
    /// <c>onRetry</c> disposes the retried attempt's response. Polly hands the caller only the FINAL
    /// outcome, so without this every intermediate 5xx/408/429 response leaks its content buffer and
    /// keeps its connection out of the handler pool until finalization: exactly under the sustained
    /// backend failure the retries exist to survive. A retried <see cref="HttpRequestException"/>
    /// carries no result, hence the null-conditional. The final response is NOT disposed here, since
    /// the caller owns it.
    /// </remarks>
    /// <param name="backoff">The backoff for an attempt whose response names no <c>Retry-After</c>.</param>
    /// <param name="timeProvider">
    /// The clock a date-form <c>Retry-After</c> is measured against; defaults to <see cref="TimeProvider.System"/>.
    /// </param>
    /// <returns>The retry policy.</returns>
    internal static AsyncRetryPolicy<HttpResponseMessage> BuildRetryPolicy(
        Func<int, TimeSpan> backoff,
        TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        return Policy
            .Handle<HttpRequestException>(IsRetryableException)
            .OrResult<HttpResponseMessage>(response => IsRetryableResponse(response, clock))
            .WaitAndRetryAsync(
                3,
                sleepDurationProvider: (attempt, outcome, _) => RetryDelay(attempt, outcome.Result, backoff, clock),
                onRetryAsync: (outcome, _, _, _) =>
                {
                    outcome.Result?.Dispose();
                    return Task.CompletedTask;
                });
    }
}
