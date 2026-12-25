using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.API.Authorization;
using MMCA.Common.API.Controllers.Administration;
using MMCA.Common.API.Startup;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Infrastructure;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Shared.Auditing;
using MMCA.Common.Shared.Auth.Permissions;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Administration;

/// <summary>
/// Pins the <c>order</c> argument of <see cref="AuditHistoryControllerBase.GetHistoryAsync"/>: both
/// values reach the reader unchanged, a missing value means newest first, and an undefined value is a
/// 400 Problem Details answer that never reaches the reader. The second half drives a real ASP.NET Core
/// host (JWT bearer, the framework's permission policies) so the query-string binding
/// (<c>?order=OldestFirst</c>, matched without regard to case) and the permission gate are the ones
/// production runs.
/// </summary>
public sealed class AuditHistoryOrderEndpointTests
{
    private const string Issuer = "audit-history-order-tests";
    private const string Audience = "audit-history-order-tests-api";
    private const string AuditorRole = "Auditor";
    private const string BystanderRole = "Bystander";
    private const string HistoryPath = "Admin/AuditHistory/AuditedOrder/42";

    private readonly Mock<IAuditTrailReader> _reader = new();

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    // -- Direct calls: the value the action hands the reader --
    [Theory]
    [InlineData(AuditHistoryOrder.NewestFirst)]
    [InlineData(AuditHistoryOrder.OldestFirst)]
    public async Task Order_ReachesTheReaderUnchanged(AuditHistoryOrder order)
    {
        SetupReader();
        var sut = CreateController();

        var result = await sut.GetHistoryAsync("AuditedOrder", "42", page: 2, pageSize: 10, order: order, cancellationToken: Ct);

        result.Result.Should().BeOfType<OkObjectResult>();
        _reader.Verify(r => r.GetForEntityAsync(typeof(AuditedOrder).FullName!, "42", 2, 10, order, Ct), Times.Once);
        _reader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NoOrder_TheReaderReceivesNewestFirst()
    {
        SetupReader();
        var sut = CreateController();

        await sut.GetHistoryAsync("AuditedOrder", "42", cancellationToken: Ct);

        _reader.Verify(
            r => r.GetForEntityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), AuditHistoryOrder.NewestFirst, It.IsAny<CancellationToken>()),
            Times.Once);
        _reader.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-1)]
    [InlineData(42)]
    public async Task UndefinedNumericOrder_Returns400ProblemDetails_ReaderNotCalled(int value)
    {
        SetupReader();
        var sut = CreateController();

        var result = await sut.GetHistoryAsync("AuditedOrder", "42", order: (AuditHistoryOrder)value, cancellationToken: Ct);

        var objectResult = result.Result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        objectResult.Value.Should().BeAssignableTo<ProblemDetails>();
        _reader.VerifyNoOtherCalls();
    }

    [Fact]
    public void Action_OrderParameter_DefaultsToNewestFirst_AndTheMemberIsReplacedNotOverloaded()
    {
        var actions = typeof(AuditHistoryControllerBase).GetMethods()
            .Where(m => m.Name == nameof(AuditHistoryControllerBase.GetHistoryAsync))
            .ToList();

        actions.Should().ContainSingle("the order argument replaces the action; no second overload is kept");
        var parameters = actions[0].GetParameters();
        parameters.Select(p => p.Name).Should().Equal("entity", "key", "page", "pageSize", "order", "cancellationToken");
        var order = parameters.Single(p => p.Name == "order");
        order.ParameterType.Should().Be<AuditHistoryOrder>();
        order.DefaultValue.Should().Be(AuditHistoryOrder.NewestFirst);
    }

    [Fact]
    public void PermissionGate_IsUnchanged_AndTheActionAddsNoAnonymousAccess()
    {
        typeof(AuditHistoryControllerBase).GetCustomAttributes<HasPermissionAttribute>()
            .Select(a => a.Permission).Should().Equal(AdministrationPermissions.ViewAuditTrail);
        typeof(AuditHistoryControllerBase).GetMethod(nameof(AuditHistoryControllerBase.GetHistoryAsync))!
            .GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Should().BeEmpty();
    }

    // -- A real host: query-string binding and the permission gate --
    [Theory]
    [InlineData("?order=OldestFirst", AuditHistoryOrder.OldestFirst)]
    [InlineData("?order=oldestfirst", AuditHistoryOrder.OldestFirst)]
    [InlineData("?order=OLDESTFIRST", AuditHistoryOrder.OldestFirst)]
    [InlineData("?order=NewestFirst", AuditHistoryOrder.NewestFirst)]
    [InlineData("?order=newestfirst", AuditHistoryOrder.NewestFirst)]
    [InlineData("", AuditHistoryOrder.NewestFirst)]
    [InlineData("?page=1&pageSize=50", AuditHistoryOrder.NewestFirst)]
    public async Task Http_OrderBindsFromTheQueryString(string query, AuditHistoryOrder expected)
    {
        SetupReader();
        await using var app = await StartHostAsync();
        using var client = AuditorClient(app);

        using var response = await client.GetAsync(new Uri(HistoryPath + query, UriKind.Relative), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _reader.Verify(
            r => r.GetForEntityAsync(typeof(AuditedOrder).FullName!, "42", It.IsAny<int>(), It.IsAny<int>(), expected, It.IsAny<CancellationToken>()),
            Times.Once);
        _reader.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("?order=Bogus")]
    [InlineData("?order=Oldest")]
    [InlineData("?order=2")]
    [InlineData("?order=-1")]
    [InlineData("?order=99")]
    public async Task Http_UndefinedOrder_Is400ProblemDetails_ReaderNotCalled(string query)
    {
        SetupReader();
        await using var app = await StartHostAsync();
        using var client = AuditorClient(app);

        using var response = await client.GetAsync(new Uri(HistoryPath + query, UriKind.Relative), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        _reader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Http_WithOrder_CallerWithoutThePermission_IsRefused_ReaderNotCalled()
    {
        SetupReader();
        await using var app = await StartHostAsync();
        using var bystander = BearerClient(app, BystanderRole);
        using var anonymous = app.GetTestClient();

        using var forbidden = await bystander.GetAsync(new Uri(HistoryPath + "?order=OldestFirst", UriKind.Relative), Ct);
        using var unauthenticated = await anonymous.GetAsync(new Uri(HistoryPath + "?order=OldestFirst", UriKind.Relative), Ct);

        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        unauthenticated.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _reader.VerifyNoOtherCalls();
    }

    // A blank route segment is the caller's mistake the endpoint documents, answered with its own code.
    [Theory]
    [InlineData("%20")]
    [InlineData("%20%20")]
    [InlineData("%09")]
    public async Task Http_BlankKey_Is400WithTheDocumentedCode_ReaderNotCalled(string key)
    {
        SetupReader();
        await using var app = await StartHostAsync();
        using var client = AuditorClient(app);

        using var response = await client.GetAsync(new Uri("Admin/AuditHistory/AuditedOrder/" + key, UriKind.Relative), Ct);

        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        body.Should().Contain(AuditHistoryControllerBase.KeyRequiredErrorCode, "a client tells the refusals apart by their code");
        _reader.VerifyNoOtherCalls();
    }

    // -- Controls --
    // Model binding refuses an undefined number before the action runs, so the answer is the automatic
    // validation problem, which names the argument and carries no code of this endpoint.
    [Theory]
    [InlineData("?order=7")]
    [InlineData("?order=Bogus")]
    public async Task Http_UndefinedOrder_IsTheAutomatic400NamingTheArgument(string query)
    {
        SetupReader();
        await using var app = await StartHostAsync();
        using var client = AuditorClient(app);

        using var response = await client.GetAsync(new Uri(HistoryPath + query, UriKind.Relative), Ct);

        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        problem.RootElement.GetProperty("errors").TryGetProperty("order", out _).Should().BeTrue();
        problem.RootElement.GetRawText().Should().NotContain(AuditHistoryControllerBase.OrderInvalidErrorCode);
        _reader.VerifyNoOtherCalls();
    }

    // -- Helpers --
    private void SetupReader() =>
        _reader.Setup(r => r.GetForEntityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<AuditHistoryOrder>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<AuditHistoryEntryDTO>());

    private AuditHistoryProbeController CreateController() =>
        new(_reader.Object) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static HttpClient AuditorClient(WebApplication app) => BearerClient(app, AuditorRole);

    private static HttpClient BearerClient(WebApplication app, string role)
    {
        var token = app.Services.GetRequiredService<ITokenService>()
            .GenerateAccessToken(900, "caller@example.com", role, "Caller");
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<WebApplication> StartHostAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var signingKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Jwt:SigningAlgorithm"] = nameof(JwtSigningAlgorithm.HS256),
            ["Jwt:SecretForKey"] = signingKey,
            ["Jwt:Issuer"] = Issuer,
            ["Jwt:Audience"] = Audience,
        });

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddCaching();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
        builder.Services.Configure<JwtSettings>(builder.Configuration.GetSection("Jwt"));
        builder.Services.AddSingleton<ITokenService, TokenService>();
        builder.Services.AddSingleton(_reader.Object);

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options => options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = Issuer,
                ValidAudience = Audience,
                IssuerSigningKey = new SymmetricSecurityKey(Convert.FromBase64String(signingKey)),
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            });
        builder.Services.AddAuthorizationPolicies();
        builder.Services.AddPermissions(grants => grants
            .Grant(AuditorRole, AdministrationPermissions.ViewAuditTrail)
            .Grant(BystanderRole, AdministrationPermissions.ManageUsers));

        builder.Services.AddControllers();
        builder.Services.AddCommonApiVersioning();

        // After the framework registrations: API versioning puts MVC's default controller discovery
        // back when it is absent (see OpenApiProbeHost).
        builder.Services.AddControllers().ConfigureApplicationPartManager(manager =>
        {
            for (var i = manager.FeatureProviders.Count - 1; i >= 0; i--)
            {
                if (manager.FeatureProviders[i] is IApplicationFeatureProvider<ControllerFeature>)
                {
                    manager.FeatureProviders.RemoveAt(i);
                }
            }

            manager.FeatureProviders.Add(new ProbeOnlyFeatureProvider());
        });

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync(Ct);
        return app;
    }

    private sealed class ProbeOnlyFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(AuditHistoryProbeController).GetTypeInfo());
    }
}
