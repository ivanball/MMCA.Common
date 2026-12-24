using System.Globalization;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Services.Api;
using MMCA.Common.UI.Services.Auth.Tokens;

namespace MMCA.Common.UI.Services.Account;

/// <summary>HTTP client for <see cref="IAccountUIService"/>.</summary>
/// <param name="httpClientFactory">Creates the API client.</param>
/// <param name="tokenStorageService">Supplies the caller's bearer token.</param>
public sealed class AccountUIService(IHttpClientFactory httpClientFactory, ITokenStorageService tokenStorageService)
    : AuthenticatedServiceBase(httpClientFactory, tokenStorageService), IAccountUIService
{
    /// <inheritdoc />
    public Task<Result> DeleteAsync(UserIdentifierType userId, CancellationToken cancellationToken = default)
    {
        var url = string.Create(CultureInfo.InvariantCulture, $"users/{userId}");

        return SendRequestAsync(
            httpClient => httpClient.DeleteAsync(new Uri(url, UriKind.Relative), cancellationToken),
            cancellationToken);
    }
}
