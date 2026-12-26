using System.Net;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Infrastructure;
using MMCA.Common.Shared.Http;

namespace MMCA.Common.API.Tests.Middleware.Errors;

/// <summary>
/// A caller whose <c>Accept</c> header leaves JSON out, against a real host with the framework's MVC and
/// exception-handler registrations: an error keeps its status and is answered in JSON, and a keyed
/// request gets JSON the first time, as its replay does.
/// </summary>
public sealed class JsonAnswerToNonJsonCallerTests
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("application/xml")]
    [InlineData("text/html")]
    [InlineData("application/json")]
    [InlineData(null)]
    public async Task ADataConflict_Answers409WithProblemJson_WhateverTheCallerAccepts(string? accept)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await SendAsync(client, HttpMethod.Post, "/probe/conflict", accept, key: null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, "the handler answered, so the status is not a bare 500");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        body.RootElement.GetProperty("title").GetString().Should().Be("Database Update Exception");
        body.RootElement.TryGetProperty("requestId", out _).Should().BeTrue("the host's customization still applies");
    }

    [Fact]
    public async Task AKeyedRequestFromAnXmlCaller_GetsTheSameJsonTheFirstTimeAndOnAReplay()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var key = Guid.NewGuid().ToString();

        using var first = await SendAsync(client, HttpMethod.Post, "/probe/keyed", "application/xml", key);
        using var replay = await SendAsync(client, HttpMethod.Post, "/probe/keyed", "application/xml", key);

        replay.Headers.Contains(IdempotencyHeaders.IdempotentReplay).Should().BeTrue("the second answer must come from the stored record");
        first.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        replay.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        (await first.Content.ReadAsStringAsync(Ct)).Should().Be(await replay.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task ARequestWithoutAKey_StillGetsTheXmlItAskedFor()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await SendAsync(client, HttpMethod.Post, "/probe/keyed", "application/xml", key: null);

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? accept, string? key)
    {
        var request = new HttpRequestMessage(method, path);
        if (accept is not null)
        {
            request.Headers.Accept.ParseAdd(accept);
        }

        if (key is not null)
        {
            request.Headers.Add(IdempotencyHeaders.IdempotencyKey, key);
        }

        return client.SendAsync(request, Ct);
    }

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCaching();
        builder.Services.AddAPI();
        builder.Services.AddCommonExceptionHandlers();
        builder.Services.AddControllers().ConfigureApplicationPartManager(manager =>
        {
            manager.ApplicationParts.Clear();
            manager.FeatureProviders.Clear();
            manager.ApplicationParts.Add(new AssemblyPart(typeof(ProbeController).Assembly));
            manager.FeatureProviders.Add(new ProbeControllerOnly());
        });

        var app = builder.Build();
        app.UseExceptionHandler();
        app.MapControllers();
        await app.StartAsync(Ct);
        return app;
    }

    private sealed class ProbeControllerOnly : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => typeInfo == typeof(ProbeController).GetTypeInfo();
    }

    [ApiController]
    [Route("probe")]
    public sealed class ProbeController : ControllerBase
    {
        [HttpPost("conflict")]
        public IActionResult Conflicting() => throw new DbUpdateConcurrencyException("stale row");

        [HttpPost("keyed")]
        [Idempotent]
        public ActionResult<ProbeAnswer> Keyed() => Ok(new ProbeAnswer { Name = "answer" });
    }

    public sealed class ProbeAnswer
    {
        public string Name { get; set; } = string.Empty;
    }
}
