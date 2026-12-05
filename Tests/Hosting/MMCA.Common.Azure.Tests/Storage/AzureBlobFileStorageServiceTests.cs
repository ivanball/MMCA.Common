using AwesomeAssertions;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces.Infrastructure.Storage;
using MMCA.Common.Azure.Storage;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Azure.Tests.Storage;

/// <summary>
/// M261: the Blob store answers a transport failure the way it answers a service failure, with a
/// <c>FileStorage.UploadFailed</c> / <c>FileStorage.DeleteFailed</c> Result, while the caller's own
/// cancellation keeps propagating. Azure.Core surfaces a network timeout after its retry policy as a
/// cancellation the caller did not request, which is not a <c>RequestFailedException</c>.
/// </summary>
public sealed class AzureBlobFileStorageServiceTests
{
    private readonly Mock<BlobContainerClient> _container = new();
    private readonly Mock<BlobClient> _blob = new();

    public AzureBlobFileStorageServiceTests() =>
        _container.Setup(c => c.GetBlobClient(It.IsAny<string>())).Returns(_blob.Object);

    private AzureBlobFileStorageService CreateSut() =>
        new(_container.Object, NullLogger<AzureBlobFileStorageService>.Instance);

    [Fact]
    public async Task UploadAsync_TimeoutTheCallerDidNotRequest_IsTheUploadFailedResult()
    {
        _blob.Setup(b => b.UploadAsync(It.IsAny<Stream>(), It.IsAny<BlobUploadOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The operation was cancelled because it exceeded the configured timeout."));
        await using var content = new MemoryStream([1]);

        var result = await CreateSut().UploadAsync("a.png", content, "image/png", FileUploadOptions.None, TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("FileStorage.UploadFailed");
        result.Errors[0].Type.Should().Be(ErrorType.Unavailable);
    }

    // G28-5: the shared transport-failure classification. A timeout after the client's own retries is
    // a Result failure, as on S3 and Cloud Storage.
    [Fact]
    public async Task UploadAsync_ATimeout_IsTheUploadFailedResult()
    {
        _blob.Setup(b => b.UploadAsync(It.IsAny<Stream>(), It.IsAny<BlobUploadOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("The operation has timed out"));
        await using var content = new MemoryStream([1]);

        var result = await CreateSut().UploadAsync("a.png", content, "image/png", FileUploadOptions.None, TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle().Which.Code.Should().Be("FileStorage.UploadFailed");
    }

    // G28-5: once the caller has cancelled, nothing is a transport failure, so an aborted call's
    // IOException propagates instead of becoming a failed Result.
    [Fact]
    public async Task UploadAsync_ATransportFailureDuringTheCallersCancellation_Propagates()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        _blob.Setup(b => b.UploadAsync(It.IsAny<Stream>(), It.IsAny<BlobUploadOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("connection aborted"));
        await using var content = new MemoryStream([1]);

        var act = () => CreateSut().UploadAsync("a.png", content, "image/png", FileUploadOptions.None, cancellation.Token);

        await act.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task UploadAsync_TheCallersOwnCancellation_StillPropagates()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        _blob.Setup(b => b.UploadAsync(It.IsAny<Stream>(), It.IsAny<BlobUploadOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cancellation.Token));
        await using var content = new MemoryStream([1]);

        var act = () => CreateSut().UploadAsync("a.png", content, "image/png", FileUploadOptions.None, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // TI-1102 + CLD-3: a service error, and a token the credential could not acquire (thrown before
    // any request reaches the service), are the failed Result the interface promises on both calls.
    public static TheoryData<string> ReportedFailures => ["service", "credential", "credential-unavailable", "timeout"];

    private static Exception Failure(string kind) => kind switch
    {
        "service" => new RequestFailedException(403, "AuthorizationPermissionMismatch"),
        "credential" => new AuthenticationFailedException("ManagedIdentityCredential authentication failed."),
        "credential-unavailable" => new CredentialUnavailableException("No managed identity endpoint found."),
        _ => new TimeoutException("The operation has timed out"),
    };

    [Theory]
    [MemberData(nameof(ReportedFailures))]
    public async Task UploadAsync_AReportedFailure_IsTheUploadFailedResult(string failure)
    {
        _blob.Setup(b => b.UploadAsync(It.IsAny<Stream>(), It.IsAny<BlobUploadOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Failure(failure));
        await using var content = new MemoryStream([1]);

        var result = await CreateSut().UploadAsync("a.png", content, "image/png", FileUploadOptions.None, TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle().Which.Code.Should().Be("FileStorage.UploadFailed");
    }

    [Theory]
    [MemberData(nameof(ReportedFailures))]
    public async Task DeleteAsync_AReportedFailure_IsTheDeleteFailedResult(string failure)
    {
        SetupDelete().ThrowsAsync(Failure(failure));

        var result = await CreateSut().DeleteAsync("a.png", TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be("FileStorage.DeleteFailed");
        result.Errors[0].Type.Should().Be(ErrorType.Unavailable);
    }

    [Fact]
    public async Task DeleteAsync_ACredentialFailureDuringTheCallersCancellation_Propagates()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        SetupDelete().ThrowsAsync(new AuthenticationFailedException("aborted"));

        var act = () => CreateSut().DeleteAsync("a.png", cancellation.Token);

        await act.Should().ThrowAsync<AuthenticationFailedException>();
    }

    private Moq.Language.Flow.ISetup<BlobContainerClient, Task<Response<bool>>> SetupDelete() =>
        _container.Setup(c => c.DeleteBlobIfExistsAsync(
            It.IsAny<string>(), It.IsAny<DeleteSnapshotsOption>(), It.IsAny<BlobRequestConditions>(), It.IsAny<CancellationToken>()));
}
