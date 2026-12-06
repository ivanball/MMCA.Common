using System.Globalization;
using System.Net.Http.Headers;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;

namespace MMCA.Common.UI.Services.Api;

/// <summary>
/// Reads a file an API endpoint produces (an export, a calendar file, a report) into memory as an
/// <see cref="ApiFile"/>: the bytes, the <c>Content-Disposition</c> file name and the content type.
/// Shared by <c>ApiFileDownloadButton</c> and by any UI service with a file-returning endpoint, so the
/// bearer handling, the size cap and the failure mapping live once.
/// <para>
/// <b>Nothing throws for a server answer or a transport fault.</b> A non-success response is read
/// through <see cref="ProblemDetailsResultReader"/> with the API's own error intact; a refused
/// connection or a client timeout becomes a failure through <see cref="HttpResultExecutor"/>; a body
/// over the cap becomes <see cref="TooLargeErrorCode"/>. Only the caller's own cancellation propagates.
/// </para>
/// <para>
/// <b>Size cap.</b> The whole body is buffered (on a Blazor Server circuit that is server memory per
/// call), so a response larger than <c>maxBytes</c> is refused: up front from its
/// <c>Content-Length</c> before any body byte is read, or as soon as a chunked body (or one whose
/// length header understates it) passes the cap.
/// </para>
/// <para>
/// <b>Retries.</b> The GET runs through the same transient-failure retry as
/// <see cref="AuthenticatedServiceBase"/> (see <see cref="IdempotentReadRetry"/>), a fresh request per
/// attempt.
/// </para>
/// </summary>
public static class ApiFileFetcher
{
    /// <summary>The default size cap: 25 MiB.</summary>
    public const long DefaultMaxBytes = 25L * 1024 * 1024;

    /// <summary>Error code for a response body larger than the caller's cap.</summary>
    public const string TooLargeErrorCode = "Http.FileTooLarge";

    internal const string TooLargeMessage = "The file is larger than this client accepts.";

    private const int ChunkSize = 81920;

    /// <summary>
    /// Sends a GET to <paramref name="requestUri"/> and reads the file it answers with.
    /// </summary>
    /// <param name="httpClient">
    /// The client to send with, typically the named <c>APIClient</c>. A client that already carries the
    /// bearer as a default header (<c>AuthenticatedServiceBase.CreateAuthenticatedClientAsync</c>) needs
    /// no <paramref name="tokenStorage"/>.
    /// </param>
    /// <param name="requestUri">The endpoint, relative to the client's base address or absolute.</param>
    /// <param name="tokenStorage">
    /// When set, the bearer is read from this storage and set on each request, and the
    /// <c>AuthDelegatingHandler</c> is told which storage owns it, so a 401 renews (or ends) the session
    /// this storage holds. Pass the CALLER's storage (the component's or circuit's scope): the handler
    /// is built in a DI scope of its own, which on a Blazor Server circuit is not the circuit's.
    /// <see langword="null"/> leaves the bearer to the client and its handler.
    /// </param>
    /// <param name="maxBytes">The largest body accepted. Defaults to <see cref="DefaultMaxBytes"/>.</param>
    /// <param name="cancellationToken">The caller's token; cancelling it propagates as an exception.</param>
    /// <returns>The file, or a failure carrying the server's error, a transport error or <see cref="TooLargeErrorCode"/>.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> requested cancellation.</exception>
    public static Task<Result<ApiFile>> GetAsync(
        HttpClient httpClient,
        Uri requestUri,
        ITokenStorageService? tokenStorage = null,
        long maxBytes = DefaultMaxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(requestUri);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        return HttpResultExecutor.ExecuteAsync(
            () => FetchAsync(httpClient, requestUri, tokenStorage, maxBytes, cancellationToken),
            cancellationToken);
    }

    private static async Task<Result<ApiFile>> FetchAsync(
        HttpClient httpClient,
        Uri requestUri,
        ITokenStorageService? tokenStorage,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var bearer = await ReadBearerAsync(tokenStorage);

        // Headers first, so the size cap runs before the body is buffered (the default completion
        // option reads the whole body inside SendAsync). A request message is single-use, so each
        // retry attempt builds its own.
        using var response = await IdempotentReadRetry.Policy.ExecuteAsync(
            async token =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
                if (!string.IsNullOrWhiteSpace(bearer))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                }

                return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            },
            cancellationToken);

        // The body of a success is the file itself, not a JSON DTO, so only a failure goes through the
        // Problem Details reader.
        if (!response.IsSuccessStatusCode)
        {
            var failure = await ProblemDetailsResultReader.ReadAsync(response, cancellationToken);
            return Result.Failure<ApiFile>(failure.Errors);
        }

        return await ReadFileAsync(response.Content, maxBytes, cancellationToken);
    }

    // Reads the bearer from the caller's storage, if one was passed, and tells the handler which
    // storage owns it, so a 401 to it renews (or ends) the session that storage holds.
    private static async Task<string?> ReadBearerAsync(ITokenStorageService? tokenStorage)
    {
        if (tokenStorage is null)
        {
            return null;
        }

        var bearer = await tokenStorage.GetAccessTokenAsync();
        if (string.IsNullOrWhiteSpace(bearer))
        {
            return null;
        }

        AuthDelegatingHandler.TrackTokenOwner(bearer, tokenStorage);
        return bearer;
    }

    private static async Task<Result<ApiFile>> ReadFileAsync(HttpContent responseContent, long maxBytes, CancellationToken cancellationToken)
    {
        var headers = responseContent.Headers;
        if (headers.ContentLength > maxBytes)
        {
            return Result.Failure<ApiFile>(TooLargeError(maxBytes));
        }

        byte[]? content;
        var body = await responseContent.ReadAsStreamAsync(cancellationToken);
        await using (body)
        {
            content = await ReadCappedAsync(body, maxBytes, cancellationToken);
        }

        if (content is null)
        {
            return Result.Failure<ApiFile>(TooLargeError(maxBytes));
        }

        var disposition = headers.ContentDisposition;
        var fileName = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"');

        return Result.Success(new ApiFile(content, fileName, headers.ContentType?.MediaType));
    }

    /// <summary>
    /// Copies <paramref name="body"/> into memory, giving up as soon as it passes
    /// <paramref name="maxBytes"/>. Covers a chunked body (no <c>Content-Length</c>) and a length
    /// header that understates the body.
    /// </summary>
    /// <returns>The bytes, or <see langword="null"/> when the body is over the cap.</returns>
    private static async Task<byte[]?> ReadCappedAsync(Stream body, long maxBytes, CancellationToken cancellationToken)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[ChunkSize];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        return buffer.ToArray();
    }

    private static Error TooLargeError(long maxBytes) =>
        // The limit goes on Source, not Message: diagnostic detail, like the transport errors.
        Error.Unexpected(TooLargeErrorCode, TooLargeMessage, string.Create(CultureInfo.InvariantCulture, $"limit: {maxBytes} bytes"));
}
