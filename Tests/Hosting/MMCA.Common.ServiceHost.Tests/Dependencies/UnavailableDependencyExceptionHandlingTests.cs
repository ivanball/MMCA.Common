using System.Collections.Concurrent;
using System.Net;
using AwesomeAssertions;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.API;
using MMCA.Common.Grpc;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace MMCA.Common.ServiceHost.Tests.Dependencies;

/// <summary>
/// An unhandled <see cref="RpcException"/> in a host that composes both exception pipelines
/// (<c>AddCommonExceptionHandlers</c> and the gRPC registrations): an internal call that found its
/// peer unavailable answers 503 whichever registration ran first, and everything else keeps the
/// answer of <c>GlobalExceptionHandler</c>.
/// </summary>
public sealed class UnavailableDependencyExceptionHandlingTests
{
    private const string InternalDetail = "Error connecting to http://identity-internal:8080";

    /// <summary>The orders and entry points a host can register the two pipelines in.</summary>
    public enum Registration
    {
        ExceptionHandlersThenServer,
        ServerThenExceptionHandlers,
        ExceptionHandlersThenClient,
        ClientThenExceptionHandlers,
    }

    public static TheoryData<Registration, StatusCode> UnavailableCases()
    {
        var cases = new TheoryData<Registration, StatusCode>();
        foreach (var registration in Enum.GetValues<Registration>())
        {
            cases.Add(registration, StatusCode.Unavailable);
            cases.Add(registration, StatusCode.DeadlineExceeded);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(UnavailableCases))]
    public async Task UnavailablePeer_Answers503_LoggedOnceAsAnError(Registration registration, StatusCode status)
    {
        var logs = new ErrorLog();
        await using var app = await StartAsync(registration, logs, new RpcException(new Status(status, InternalDetail)));
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        body.Should().Contain("\"status\":503");
        body.Should().NotContain("identity-internal", "the RPC detail names internal hosts");
        logs.Errors.Should().ContainSingle().Which.Should().BeOfType<RpcException>();
    }

    // Problem Details are written only to a client that accepts JSON; the status is owed to every client.
    [Fact]
    public async Task UnavailablePeer_ClientNotAcceptingJson_Answers503_LoggedOnceAsAnError()
    {
        var logs = new ErrorLog();
        await using var app = await StartAsync(
            Registration.ExceptionHandlersThenServer,
            logs,
            new RpcException(new Status(StatusCode.Unavailable, InternalDetail)));
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("text/csv");

        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        logs.Errors.Should().ContainSingle();
    }

    [Theory]
    [InlineData(typeof(BrokenCircuitException))]
    [InlineData(typeof(TimeoutRejectedException))]
    [InlineData(typeof(RateLimiterRejectedException))]
    public async Task PlainPipelineRejection_Answers503_LoggedOnceAsAnError(Type rejection)
    {
        var logs = new ErrorLog();
        await using var app = await StartAsync(
            Registration.ExceptionHandlersThenServer,
            logs,
            (Exception)Activator.CreateInstance(rejection)!);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        logs.Errors.Should().ContainSingle().Which.Should().BeOfType(rejection);
    }

    // The gRPC client reports a call its resilience pipeline refused as status Internal, with the
    // pipeline's exception behind it.
    [Theory]
    [InlineData(typeof(BrokenCircuitException))]
    [InlineData(typeof(TimeoutRejectedException))]
    [InlineData(typeof(RateLimiterRejectedException))]
    public async Task PipelineRejectionBehindAnRpcException_Answers503_LoggedOnceAsAnError(Type rejection)
    {
        var logs = new ErrorLog();
        var refused = (Exception)Activator.CreateInstance(rejection)!;
        await using var app = await StartAsync(
            Registration.ExceptionHandlersThenServer,
            logs,
            new RpcException(new Status(StatusCode.Internal, InternalDetail, refused)));
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        logs.Errors.Should().ContainSingle().Which.Should().BeOfType<RpcException>();
    }

    [Theory]
    [InlineData(Registration.ExceptionHandlersThenServer)]
    [InlineData(Registration.ServerThenExceptionHandlers)]
    [InlineData(Registration.ExceptionHandlersThenClient)]
    [InlineData(Registration.ClientThenExceptionHandlers)]
    public async Task AHostHandlerRegisteredEarlier_StillWins(Registration registration)
    {
        await using var app = await StartAsync(
            registration,
            new ErrorLog(),
            new RpcException(new Status(StatusCode.Unavailable, InternalDetail)),
            services => services.AddExceptionHandler<HostHandler>());
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    // -- Controls --
    [Theory]
    [InlineData(StatusCode.NotFound)]
    [InlineData(StatusCode.Internal)]
    [InlineData(StatusCode.Unauthenticated)]
    public async Task AnyOtherRpcStatus_StillAnswers500(StatusCode status)
    {
        await using var app = await StartAsync(
            Registration.ExceptionHandlersThenServer,
            new ErrorLog(),
            new RpcException(new Status(status, InternalDetail)));
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Theory]
    [InlineData(StatusCode.Cancelled)]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.DeadlineExceeded)]
    public async Task RequestAbortedByTheCaller_IsNotTurnedInto503(StatusCode status)
    {
        await using var app = await StartAsync(Registration.ExceptionHandlersThenServer, new ErrorLog(), exception: null);
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        var context = new DefaultHttpContext { RequestServices = app.Services, RequestAborted = aborted.Token };
        var exception = new RpcException(new Status(status, "Call canceled by the client."));

        foreach (var handler in app.Services.GetServices<IExceptionHandler>())
        {
            if (await handler.TryHandleAsync(context, exception, CancellationToken.None))
            {
                break;
            }
        }

        context.Response.StatusCode.Should().NotBe(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<WebApplication> StartAsync(
        Registration registration,
        ErrorLog logs,
        Exception? exception,
        Action<IServiceCollection>? registerFirst = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);

        var services = builder.Services;
        registerFirst?.Invoke(services);
        switch (registration)
        {
            case Registration.ExceptionHandlersThenServer:
                services.AddCommonExceptionHandlers();
                services.AddGrpcServiceDefaults();
                break;
            case Registration.ServerThenExceptionHandlers:
                services.AddGrpcServiceDefaults();
                services.AddCommonExceptionHandlers();
                break;
            case Registration.ExceptionHandlersThenClient:
                services.AddCommonExceptionHandlers();
                services.AddTypedGrpcClient<PeerClient>("peer");
                break;
            case Registration.ClientThenExceptionHandlers:
                services.AddTypedGrpcClient<PeerClient>("peer");
                services.AddCommonExceptionHandlers();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(registration), registration, "Unknown registration.");
        }

        var app = builder.Build();
        app.UseExceptionHandler();
        app.Run(_ => exception is null ? Task.CompletedTask : Task.FromException(exception));
        await app.StartAsync();
        return app;
    }

    /// <summary>A gRPC client that is registered and never called.</summary>
    public sealed class PeerClient(CallInvoker callInvoker) : ClientBase(callInvoker);

    /// <summary>A host's own answer for an unavailable peer.</summary>
    private sealed class HostHandler : IExceptionHandler
    {
        public ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
            return ValueTask.FromResult(true);
        }
    }

    /// <summary>The exceptions the framework logged at Error.</summary>
    private sealed class ErrorLog : ILoggerProvider
    {
        private readonly ConcurrentQueue<Exception?> _errors = new();

        public IReadOnlyList<Exception?> Errors => [.. _errors];

        public ILogger CreateLogger(string categoryName) =>
            new Logger(categoryName.StartsWith("MMCA.", StringComparison.Ordinal) ? _errors : null);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<Exception?>? errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error)
                {
                    errors?.Enqueue(exception);
                }
            }
        }
    }
}
