using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Shared.Abstractions;

// The fixtures are SHAPES for the scan to classify: unused type parameters and never-instantiated
// nested classes are the point, not an oversight.
#pragma warning disable S2326, S1144

namespace MMCA.Common.Application.Tests.DependencyInjection;

// Shapes the scan and decoration differential runs both mechanisms over. Each one exists to pin an
// edge of the scan rules (visibility, nesting, abstractness, generic arity, base-class matches) or of
// decoration (open generic over closed registrations, instance and factory originals, stacking).
public interface IScanProbe<T>
{
    int Probe() => 0;
}

public interface IOtherProbe
{
    int Other() => 0;
}

public sealed class PublicProbe : IScanProbe<int>, IOtherProbe, IDisposable
{
    public void Dispose()
    {
    }
}

internal sealed class InternalProbe : IScanProbe<int>;

public abstract class AbstractProbe : IScanProbe<int>;

public sealed class GenericProbe<T> : IScanProbe<T>, IOtherProbe;

public sealed class MultiGenericProbe<T1, T2> : IScanProbe<T1>, IOtherProbe;

public sealed class FewerClosedProbe<T1, T2> : IScanProbe<int>;

public sealed class ClosedArityProbe<T> : IScanProbe<string>;

public abstract class ProbeBase<T> : IScanProbe<T>;

public sealed class DerivedProbe : ProbeBase<string>, IOtherProbe;

public sealed record RecordProbe : IScanProbe<bool>;

public sealed class OuterProbes
{
    public sealed class NestedPublicProbe : IScanProbe<long>;

    internal sealed class NestedInternalProbe : IScanProbe<long>;

    private sealed class NestedPrivateProbe : IScanProbe<long>;
}

public interface IProbeService
{
    string Name { get; }
}

public sealed class ProbeService(string name) : IProbeService
{
    public ProbeService()
        : this("type")
    {
    }

    public string Name => name;
}

public sealed class ProbeDecorator(IProbeService inner) : IProbeService
{
    public string Name => "decorated(" + inner.Name + ")";
}

public sealed class ProbeFuncDecorator(IProbeService inner, string tag) : IProbeService
{
    public string Name => tag + "(" + inner.Name + ")";
}

public sealed record DecorationPingA;

public sealed record DecorationPingB;

public sealed record DecorationPingC;

public sealed class DecorationPingAHandler : ICommandHandler<DecorationPingA, Result>
{
    public Task<Result> HandleAsync(DecorationPingA command, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success());
}

public sealed class DecorationPingBHandler : ICommandHandler<DecorationPingB, Result>
{
    public Task<Result> HandleAsync(DecorationPingB command, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success());
}

public sealed class DecorationPingCHandler : ICommandHandler<DecorationPingC, Result>
{
    public Task<Result> HandleAsync(DecorationPingC command, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success());
}

public sealed class OpenDecorationHandler<TCommand, TResult> : ICommandHandler<TCommand, TResult>
{
    public Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public sealed class OuterDecorationDecorator<TCommand, TResult>(ICommandHandler<TCommand, TResult> inner)
    : ICommandHandler<TCommand, TResult>
{
    public Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default) =>
        inner.HandleAsync(command, cancellationToken);
}

public sealed class MiddleDecorationDecorator<TCommand, TResult>(ICommandHandler<TCommand, TResult> inner)
    : ICommandHandler<TCommand, TResult>
{
    public Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default) =>
        inner.HandleAsync(command, cancellationToken);
}

public sealed class InnerDecorationDecorator<TCommand, TResult>(ICommandHandler<TCommand, TResult> inner)
    : ICommandHandler<TCommand, TResult>
{
    public Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default) =>
        inner.HandleAsync(command, cancellationToken);
}
