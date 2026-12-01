using Grpc.Core;
using Grpc.Core.Interceptors;
using MMCA.Common.Shared.Resilience;

namespace MMCA.Common.Grpc.Interceptors;

/// <summary>
/// Client-side gRPC interceptor that gives a unary call with no deadline the framework default,
/// <see cref="HttpResilienceDefaults.GrpcCallDeadline"/>, so no typed client waits on a hung peer until
/// the HTTP attempt timeout and every adapter stops carrying its own deadline constant. A deadline the
/// caller set, <see cref="DateTime.MaxValue"/> included, is left as it is. Streaming calls are not
/// touched: a stream may legitimately stay open far longer than one unary budget.
/// Registered on every client by <c>AddTypedGrpcClient</c>.
/// </summary>
/// <param name="timeProvider">The clock the default deadline is measured from.</param>
internal sealed class GrpcDefaultDeadlineInterceptor(TimeProvider timeProvider) : Interceptor
{
    /// <inheritdoc />
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        return continuation(request, WithDefaultDeadline(context));
    }

    /// <inheritdoc />
    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        BlockingUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        return continuation(request, WithDefaultDeadline(context));
    }

    private ClientInterceptorContext<TRequest, TResponse> WithDefaultDeadline<TRequest, TResponse>(
        ClientInterceptorContext<TRequest, TResponse> context)
        where TRequest : class
        where TResponse : class =>
        context.Options.Deadline is not null
            ? context
            : new ClientInterceptorContext<TRequest, TResponse>(
                context.Method,
                context.Host,
                context.Options.WithDeadline(timeProvider.GetUtcNow().UtcDateTime + HttpResilienceDefaults.GrpcCallDeadline));
}
