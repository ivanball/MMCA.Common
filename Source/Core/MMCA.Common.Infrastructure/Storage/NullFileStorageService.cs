using MMCA.Common.Application.Interfaces.Infrastructure.Storage;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Storage;

/// <summary>
/// Unconfigured file storage (ADR-045). Uploads fail with a clear error so feature endpoints
/// degrade cleanly; deletes succeed (there is nothing to delete). Swapped out by
/// a storage adapter: <c>AddAzureBlobFileStorage(configuration)</c> from <c>MMCA.Common.Azure</c>
/// (Azure Blob Storage), <c>AddS3FileStorage(configuration)</c> from <c>MMCA.Common.Aws</c>
/// (Amazon S3 and S3-compatible stores such as Cloudflare R2 and MinIO) or
/// <c>AddGoogleCloudStorage(configuration)</c> from <c>MMCA.Common.Gcp</c> (Google Cloud Storage).
/// </summary>
public sealed class NullFileStorageService : IFileStorageService
{
    /// <inheritdoc />
    public bool IsConfigured => false;

    /// <inheritdoc />
    public Task<Result<Uri>> UploadAsync(string blobName, Stream content, string contentType, CancellationToken cancellationToken = default) =>
        Task.FromResult(NotConfigured());

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "Grandfathered public overload released after the v1.152 baseline while RS0026/RS0027 were off; changing its signature is a breaking change (RS0026/RS0027 baseline)")]
    public Task<Result<Uri>> UploadAsync(string blobName, Stream content, string contentType, FileUploadOptions options, CancellationToken cancellationToken = default) =>
        Task.FromResult(NotConfigured());

    /// <inheritdoc />
    public Task<Result> DeleteAsync(string blobName, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success());

    private static Result<Uri> NotConfigured() =>
        Result.Failure<Uri>(Error.Unexpected(
            code: "FileStorage.NotConfigured",
            message: "No file storage is configured for this host.",
            source: nameof(NullFileStorageService)));
}
