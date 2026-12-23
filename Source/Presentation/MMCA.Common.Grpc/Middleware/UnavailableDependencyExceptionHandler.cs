using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace MMCA.Common.Grpc.Middleware;

/// <summary>Claims no exception.</summary>
internal sealed class UnavailableDependencyExceptionHandler : IExceptionHandler
{
    /// <inheritdoc />
    public ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);
}
