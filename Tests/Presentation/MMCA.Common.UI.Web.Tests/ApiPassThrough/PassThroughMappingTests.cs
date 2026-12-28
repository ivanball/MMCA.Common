using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Web.ApiPassThrough;

namespace MMCA.Common.UI.Web.Tests.ApiPassThrough;

/// <summary>
/// What a host may ask of the two mappings and what it gets: literal paths only, no header name that
/// would let the caller speak for the website, the proxy registration they stand on, and endpoints
/// that need no sign-in and no antiforgery token and stay out of the API description.
/// </summary>
public sealed class PassThroughMappingTests
{
    private const string NoticePath = "/notices/payments";
    private const string CallbackPath = "/signin-google";

    public static TheoryData<string?> NotLiteralPaths =>
        [
            new TheoryDataRow<string?>(null),
            string.Empty,
            " ",
            "/",
            "notices/payments",
            "/notices/payments/",
            "/notices/{provider}",
            "/notices/{**rest}",
            "/notices/*",
            "/notices/payments?tenant=1",
            "/notices/pay ments",
            "/notices/payments\t",
        ];

    public static TheoryData<string> Mappings => [NoticePath, CallbackPath];

    [Theory]
    [MemberData(nameof(NotLiteralPaths))]
    public Task ANoticePathThatIsNotLiteral_IsRefused(string? path) =>
        AssertRefusedAsync(endpoints => endpoints.MapProviderNotice(path!, "/webhooks/payments", []));

    [Theory]
    [MemberData(nameof(NotLiteralPaths))]
    public Task ANoticeApiPathThatIsNotLiteral_IsRefused(string? apiPath) =>
        AssertRefusedAsync(endpoints => endpoints.MapProviderNotice(NoticePath, apiPath!, []));

    [Theory]
    [MemberData(nameof(NotLiteralPaths))]
    public Task ACallbackPathThatIsNotLiteral_IsRefused(string? path) =>
        AssertRefusedAsync(endpoints => endpoints.MapSignInCallback(path!));

    [Theory]
    [MemberData(nameof(NotLiteralPaths))]
    public Task ACallbackApiPathThatIsNotLiteral_IsRefused(string? apiPath) =>
        apiPath is null
            ? AssertAcceptedAsync(endpoints => endpoints.MapSignInCallback(CallbackPath, apiPath))
            : AssertRefusedAsync(endpoints => endpoints.MapSignInCallback(CallbackPath, apiPath));

    [Theory]
    [InlineData("Cookie")]
    [InlineData("cookie")]
    [InlineData("Host")]
    [InlineData("HOST")]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-Forwarded-Host")]
    [InlineData("x-forwarded-proto")]
    [InlineData("X-Forwarded-Prefix")]
    public Task AHeaderThatSpeaksForTheWebsite_CannotBeNamed(string header) =>
        AssertRefusedAsync(
            endpoints => endpoints.MapProviderNotice(NoticePath, "/webhooks/payments", ["Stripe-Signature", header]));

    [Fact]
    public async Task ANoticeWithoutTheProxyRegistration_FailsTheBoot_NamingIt()
    {
        var act = () => PassThroughSite.StartAsync(
            endpoints => endpoints.MapProviderNotice(NoticePath, "/webhooks/payments", []), optIn: false);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*AddCommonSameOriginApiProxy*");
    }

    [Fact]
    public async Task ACallbackWithoutTheProxyRegistration_FailsTheBoot_NamingIt()
    {
        var act = () => PassThroughSite.StartAsync(endpoints => endpoints.MapSignInCallback(CallbackPath), optIn: false);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*AddCommonSameOriginApiProxy*");
    }

    // A host whose fallback policy lets nobody in, with the antiforgery middleware a Blazor host runs:
    // a stranger's form post and a stranger's callback still reach the API.
    [Fact]
    public async Task BothMappings_AnswerAStranger_InAHostThatRequiresASignIn()
    {
        await using var site = await PassThroughSite.StartAsync(
            Map,
            services: services =>
            {
                services.AddAntiforgery();
                services.AddAuthorizationBuilder()
                    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build());
            },
            afterRouting: app =>
            {
                app.UseAuthorization();
                app.UseAntiforgery();
            });
        using var notice = PassThroughSite.Request(
            HttpMethod.Post, NoticePath, new FormUrlEncodedContent([new KeyValuePair<string, string>("payment", "42")]));
        using var callback = PassThroughSite.Request(HttpMethod.Get, CallbackPath);

        using var noticeResponse = await site.SendAsync(notice);
        using var callbackResponse = await site.SendAsync(callback);

        noticeResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        callbackResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        site.Api.Received.Select(received => received.Path).Should().Equal("/webhooks/payments", CallbackPath);
    }

    [Theory]
    [MemberData(nameof(Mappings))]
    public async Task TheEndpoint_IsAnonymous_WithoutAntiforgery_AndOutOfTheDescription(string path)
    {
        await using var site = await PassThroughSite.StartAsync(Map);

        var metadata = Endpoint(site, path).Metadata;

        metadata.GetMetadata<IAllowAnonymous>().Should().NotBeNull();
        (metadata.GetMetadata<IAntiforgeryMetadata>()?.RequiresValidation ?? false).Should().BeFalse();
        metadata.GetMetadata<IExcludeFromDescriptionMetadata>()!.ExcludeFromDescription.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Mappings))]
    public async Task TheReturnedBuilder_ConfiguresThatEndpoint(string path)
    {
        var mark = new object();
        await using var site = await PassThroughSite.StartAsync(endpoints =>
        {
            IEndpointConventionBuilder notice = endpoints.MapProviderNotice(NoticePath, "/webhooks/payments", []);
            IEndpointConventionBuilder callback = endpoints.MapSignInCallback(CallbackPath);
            (path == NoticePath ? notice : callback).Add(endpoint => endpoint.Metadata.Add(mark));
        });

        Endpoint(site, path).Metadata.Should().Contain(mark);
        Endpoint(site, path == NoticePath ? CallbackPath : NoticePath).Metadata.Should().NotContain(mark);
    }

    private static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapProviderNotice(NoticePath, "/webhooks/payments", []);
        endpoints.MapSignInCallback(CallbackPath);
    }

    private static RouteEndpoint Endpoint(PassThroughSite site, string path) =>
        site.Host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(endpoint => string.Equals(endpoint.RoutePattern.RawText, path, StringComparison.Ordinal));

    private static async Task AssertRefusedAsync(Action<IEndpointRouteBuilder> map)
    {
        var act = () => PassThroughSite.StartAsync(map);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private static async Task AssertAcceptedAsync(Action<IEndpointRouteBuilder> map)
    {
        await using var site = await PassThroughSite.StartAsync(map);

        site.Host.Services.GetRequiredService<EndpointDataSource>().Endpoints.Should().NotBeEmpty();
    }
}
