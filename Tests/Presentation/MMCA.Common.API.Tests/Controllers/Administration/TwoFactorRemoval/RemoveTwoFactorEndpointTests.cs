using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using MMCA.Common.API.Controllers.Administration;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.API.Tests.Controllers.Administration.TwoFactorRemoval;

/// <summary>
/// <c>POST Admin/Users/{userId}/two-factor/remove</c> over HTTP: what reaches the removal service, what
/// comes back for a success and for each kind of refusal, who may call it, and the 404 of an app that
/// registered no removal service.
/// </summary>
public sealed class RemoveTwoFactorEndpointTests
{
    private const string Endpoint = "/Admin/Users/4207/two-factor/remove";
    private const string Check = "Passport shown on a video call";
    private const string CheckBody = """{ "identityCheck": "Passport shown on a video call" }""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARemoval_Is200_AndSaysWhetherThePersonWasNotified(bool notified)
    {
        var removal = new RecordingRemovalService { Answer = Result.Success(new TwoFactorRemovalResponse(notified)) };
        await using var host = await TwoFactorRemovalTestHost.StartAsync(removal);
        using var client = host.StaffClient();

        using var response = await PostAsync(client, CheckBody);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await BodyAsync(response)).GetProperty("personNotified").GetBoolean().Should().Be(notified);
        removal.Calls.Should().Equal(new RemovalCall(TwoFactorRemovalTestHost.ActorId, 4207, Check));
    }

    [Fact]
    public async Task ABodyWithoutTheCheck_IsTheServicesToRefuse()
    {
        var removal = new RecordingRemovalService
        {
            Answer = Failure(Error.Validation("UserAdministration.IdentityCheckInvalid", "Say how you checked.", "identityCheck")),
        };
        await using var host = await TwoFactorRemovalTestHost.StartAsync(removal);
        using var client = host.StaffClient();

        using var response = await PostAsync(client, "{}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        removal.Calls.Should().ContainSingle().Which.IdentityCheck.Should().BeNull();
    }

    [Theory]
    [InlineData(ErrorType.Validation, "UserAdministration.IdentityCheckInvalid", HttpStatusCode.BadRequest)]
    [InlineData(ErrorType.Forbidden, "UserAdministration.Self", HttpStatusCode.Forbidden)]
    [InlineData(ErrorType.Forbidden, "UserAdministration.PrivilegeCeiling", HttpStatusCode.Forbidden)]
    [InlineData(ErrorType.NotFound, "User.NotFound", HttpStatusCode.NotFound)]
    [InlineData(ErrorType.Conflict, "Authentication.TwoFactorNotEnrolled", HttpStatusCode.Conflict)]
    [InlineData(ErrorType.Unexpected, "UserAdministration.RemovalNotRecorded", HttpStatusCode.InternalServerError)]
    public async Task ARefusal_BecomesItsStatus_WithItsCode(ErrorType type, string code, HttpStatusCode expected)
    {
        var refusal = Error.Validation(code, "Refused.", "userId") with { Type = type };
        await using var host = await TwoFactorRemovalTestHost.StartAsync(new RecordingRemovalService { Answer = Failure(refusal) });
        using var client = host.StaffClient();

        using var response = await PostAsync(client, CheckBody);

        response.StatusCode.Should().Be(expected);
        (await BodyAsync(response)).GetProperty("errors").EnumerateArray().Single().GetProperty("code").GetString().Should().Be(code);
    }

    [Fact]
    public async Task AnAppWithoutARemovalService_Answers404()
    {
        await using var host = await TwoFactorRemovalTestHost.StartAsync(removal: null);
        using var client = host.StaffClient();

        using var response = await PostAsync(client, CheckBody);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ACallerWithoutUsersManage_Is403_AndTheServiceIsNotAsked()
    {
        var removal = new RecordingRemovalService();
        await using var host = await TwoFactorRemovalTestHost.StartAsync(removal);
        using var client = host.BystanderClient();

        using var response = await PostAsync(client, CheckBody);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        removal.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAnonymousCaller_Is401_AndTheServiceIsNotAsked()
    {
        var removal = new RecordingRemovalService();
        await using var host = await TwoFactorRemovalTestHost.StartAsync(removal);
        using var client = host.AnonymousClient();

        using var response = await PostAsync(client, CheckBody);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        removal.Calls.Should().BeEmpty();
    }

    [Fact]
    public void TheAction_IsDeclaredNonIdempotent_WithItsReason()
    {
        var action = typeof(UsersAdminControllerBase<TestUserDto>).GetMethod("RemoveTwoFactorAsync")!;

        action.GetCustomAttribute<HttpPostAttribute>()!.Template.Should().Be("{userId}/two-factor/remove");
        action.GetCustomAttribute<NonIdempotentAttribute>()!.Justification.Should().NotBeNullOrWhiteSpace();
    }

    private static Result<TwoFactorRemovalResponse> Failure(Error error) => Result.Failure<TwoFactorRemovalResponse>(error);

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.PostAsync(new Uri(Endpoint, UriKind.Relative), content, Ct);
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));
}
