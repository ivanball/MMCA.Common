using System.Net;
using AwesomeAssertions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Testing.UI;
using MMCA.Common.UI.Services.Account;

namespace MMCA.Common.UI.Tests.Services.Account;

/// <summary>
/// Tests for <see cref="AccountUIService"/>: the erasure is one bearer-authenticated DELETE of the
/// account's own <c>users</c> resource, and a refusal comes back as a failure with its type intact.
/// </summary>
public sealed class AccountUIServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DeleteAsync_SendsOneAuthenticatedDeleteOfTheAccount()
    {
        var handler = new CapturingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var result = await CreateSut(handler).DeleteAsync(42, Ct);

        result.IsSuccess.Should().BeTrue();
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Delete);
        request.Path.Should().Be("/users/42");
        request.Authorization.Should().Be("Bearer test-token");
    }

    [Fact]
    public async Task DeleteAsync_WhenTheServerRefuses_ReturnsTheFailure()
    {
        var handler = new CapturingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var result = await CreateSut(handler).DeleteAsync(42, Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().Contain(error => error.Type == ErrorType.Forbidden);
    }

    private static AccountUIService CreateSut(CapturingHttpMessageHandler handler) =>
        new(HttpTestDoubles.ClientFactory(handler), HttpTestDoubles.TokenStorage("test-token"));
}
