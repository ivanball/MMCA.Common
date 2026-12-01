using AwesomeAssertions;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Grpc.Interceptors;
using MMCA.Common.Shared.Resilience;
using Xunit;

namespace MMCA.Common.Grpc.Tests;

/// <summary>
/// G13-12: a unary call whose caller set no deadline gets <see cref="HttpResilienceDefaults.GrpcCallDeadline"/>
/// from the shared typed-client helper; a deadline the caller set is left alone.
/// </summary>
public sealed class GrpcDefaultDeadlineInterceptorTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private static readonly Method<string, string> UnaryMethod = new(
        MethodType.Unary,
        "test.Echo",
        "Echo",
        Marshallers.Create<string>(_ => [], _ => string.Empty),
        Marshallers.Create<string>(_ => [], _ => string.Empty));

    private readonly GrpcDefaultDeadlineInterceptor _sut = new(new FakeTimeProvider(Now));

    [Fact]
    public void AsyncUnaryCall_WithNoDeadline_GetsTheDefault()
    {
        var seen = InvokeAsyncUnary(default);

        seen.Should().Be(Now.UtcDateTime + HttpResilienceDefaults.GrpcCallDeadline);
        seen!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void AsyncUnaryCall_WithACallerDeadline_KeepsIt()
    {
        var callerDeadline = Now.UtcDateTime.AddSeconds(30);

        InvokeAsyncUnary(new CallOptions(deadline: callerDeadline)).Should().Be(callerDeadline);
    }

    [Fact]
    public void AsyncUnaryCall_WithAnExplicitlyUnboundedDeadline_KeepsIt() =>
        InvokeAsyncUnary(new CallOptions(deadline: DateTime.MaxValue)).Should().Be(DateTime.MaxValue);

    [Fact]
    public void BlockingUnaryCall_WithNoDeadline_GetsTheDefault()
    {
        DateTime? seen = null;
        _sut.BlockingUnaryCall(
            "request",
            new ClientInterceptorContext<string, string>(UnaryMethod, host: null, default),
            (_, context) =>
            {
                seen = context.Options.Deadline;
                return "response";
            });

        seen.Should().Be(Now.UtcDateTime + HttpResilienceDefaults.GrpcCallDeadline);
    }

    [Fact]
    public void BlockingUnaryCall_WithACallerDeadline_KeepsIt()
    {
        var callerDeadline = Now.UtcDateTime.AddSeconds(1);
        DateTime? seen = null;
        _sut.BlockingUnaryCall(
            "request",
            new ClientInterceptorContext<string, string>(UnaryMethod, host: null, new CallOptions(deadline: callerDeadline)),
            (_, context) =>
            {
                seen = context.Options.Deadline;
                return "response";
            });

        seen.Should().Be(callerDeadline);
    }

    [Fact]
    public void AsyncUnaryCall_KeepsTheRestOfTheCallOptions()
    {
        var headers = new Metadata { { "x-test", "1" } };
        ClientInterceptorContext<string, string>? seen = null;
        _sut.AsyncUnaryCall(
            "request",
            new ClientInterceptorContext<string, string>(UnaryMethod, "host", new CallOptions(headers: headers)),
            (_, context) =>
            {
                seen = context;
                return NewCall();
            });

        seen!.Value.Options.Headers.Should().BeSameAs(headers);
        seen.Value.Host.Should().Be("host");
        seen.Value.Method.Should().BeSameAs(UnaryMethod);
    }

    private DateTime? InvokeAsyncUnary(CallOptions options)
    {
        DateTime? seen = null;
        _sut.AsyncUnaryCall(
            "request",
            new ClientInterceptorContext<string, string>(UnaryMethod, host: null, options),
            (_, context) =>
            {
                seen = context.Options.Deadline;
                return NewCall();
            });
        return seen;
    }

    private static AsyncUnaryCall<string> NewCall() => new(
        Task.FromResult("response"),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => [],
        () => { });
}
