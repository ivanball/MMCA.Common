using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.UI.Services.Auth.Tokens;

namespace MMCA.Common.UI.Services.Api;

/// <summary>
/// Base HTTP service for join/child entities that support POST (add) and DELETE (remove) but no
/// standalone reads: the many-to-many sibling of <see cref="EntityServiceBase{TEntityDTO, TId}"/>.
/// Uses the named <c>"APIClient"</c> HTTP client with the JWT Bearer token applied via
/// <see cref="AuthenticatedServiceBase.CreateAuthenticatedClientAsync"/> (join endpoints sit behind
/// <c>[Authorize]</c> like their parent CRUD endpoints) and returns every outcome as a
/// <see cref="Result"/>, with the API's own <see cref="ErrorType"/> preserved by
/// <see cref="ProblemDetailsResultReader"/>. A join POST carries an <c>Idempotency-Key</c> held across
/// every retry attempt, as <see cref="EntityServiceBase{TEntityDTO, TId}.AddAsync"/> does, because the
/// join creates are <c>[Idempotent]</c> endpoints. Module-specific services derive from this, supply their
/// relative endpoint, and add typed <c>AddAsync</c>/<c>DeleteAsync</c> wrappers over
/// <see cref="PostAsync{TResponse}"/> / <see cref="DeleteByIdAsync"/>.
/// </summary>
public abstract class ChildEntityServiceBase(
    IHttpClientFactory httpClientFactory,
    ITokenStorageService tokenStorageService,
    string endpoint) : AuthenticatedServiceBase(httpClientFactory, tokenStorageService)
{
    /// <summary>
    /// POSTs the join-entity payload and reads the created entity back from the response body.
    /// </summary>
    /// <typeparam name="TResponse">The DTO the endpoint answers with.</typeparam>
    /// <param name="request">
    /// The payload to post, typically an anonymous object. Declared as <see cref="object"/> on
    /// purpose: only the response type is named at the call site, so an anonymous payload can still
    /// be posted (a generic request parameter would force the caller to name a type it cannot spell).
    /// <see cref="System.Text.Json"/> serializes the runtime type for an <see cref="object"/> declaration.
    /// </param>
    /// <param name="cancellationToken">Cancellation token; caller cancellation still propagates as an exception.</param>
    /// <returns>The created DTO, or the errors the API described.</returns>
    /// <remarks>
    /// The POST carries an <c>Idempotency-Key</c> minted once per call and runs through
    /// <see cref="AuthenticatedServiceBase.RetryPolicy"/>, which resends a POST only when it carries
    /// one: every automatic retry holds the same key, so an attempt that landed and lost its response
    /// is replayed by the endpoint's <c>[Idempotent]</c> filter instead of being refused as a
    /// duplicate join row. A manual retry by the user is a new call with a new key.
    /// </remarks>
    protected Task<Result<TResponse>> PostAsync<TResponse>(object request, CancellationToken cancellationToken) =>
        SendRequestAsync<TResponse>(
            httpClient => httpClient.PostAsJsonAsync(new Uri(endpoint, UriKind.Relative), request, cancellationToken),
            cancellationToken,
            idempotencyKey: NewIdempotencyKey());

    /// <summary>
    /// POSTs the join-entity payload without reading a body back, for an endpoint that answers 204.
    /// </summary>
    /// <param name="request">The payload to post, typically an anonymous object.</param>
    /// <param name="cancellationToken">Cancellation token; caller cancellation still propagates as an exception.</param>
    /// <returns>Success for any 2xx, otherwise the errors the API described.</returns>
    /// <remarks>
    /// Carries an <c>Idempotency-Key</c> held across every automatic retry, as
    /// <see cref="PostAsync{TResponse}"/> does.
    /// </remarks>
    protected Task<Result> PostAsync(object request, CancellationToken cancellationToken) =>
        SendRequestAsync(
            httpClient => httpClient.PostAsJsonAsync(new Uri(endpoint, UriKind.Relative), request, cancellationToken),
            cancellationToken,
            idempotencyKey: NewIdempotencyKey());

    /// <summary>
    /// DELETEs the join entity by id. A join row that is not there answers 404, which arrives as an
    /// <see cref="ErrorType.NotFound"/> failure rather than the old <see langword="false"/>, so the
    /// caller can still tell "nothing to remove" apart from "the remove failed".
    /// </summary>
    /// <param name="id">The join entity's identifier, already formatted for the route.</param>
    /// <param name="cancellationToken">Cancellation token; caller cancellation still propagates as an exception.</param>
    /// <returns>Success for any 2xx, otherwise the errors the API described.</returns>
    /// <remarks>
    /// Runs through <see cref="AuthenticatedServiceBase.RetryPolicy"/> like
    /// <see cref="EntityServiceBase{TEntityDTO, TId}.DeleteAsync"/>: a DELETE is replay-safe, so a
    /// transient failure or a 429 is retried instead of failing the remove. It carries no
    /// <c>Idempotency-Key</c>.
    /// </remarks>
    protected Task<Result> DeleteByIdAsync(string id, CancellationToken cancellationToken)
    {
        var url = $"{endpoint}/{id}";
        return SendRequestAsync(
            httpClient => httpClient.DeleteAsync(new Uri(url, UriKind.Relative), cancellationToken),
            cancellationToken);
    }
}
