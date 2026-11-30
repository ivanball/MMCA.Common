using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Creates a <typeparamref name="TResult"/> failure from a set of errors, for the decorators that
/// short-circuit the pipeline without invoking the inner handler.
/// </summary>
/// <typeparam name="TResult">The handler's result type: <see cref="Result"/> or <see cref="Result{T}"/>.</typeparam>
/// <remarks>
/// The factory delegate is built on the FIRST short-circuit for each closed type, never in a static
/// constructor. <see cref="ResultFailureFactory"/> supports only <see cref="Result"/> and
/// <see cref="Result{T}"/>; an eager initializer would turn an unsupported
/// <typeparamref name="TResult"/> into a <see cref="TypeInitializationException"/> at RESOLVE time
/// (the pipeline decorates every handler unconditionally) for a handler that never short-circuits.
/// A benign duplicate build under a race produces an equivalent delegate, and the happy path never
/// touches it.
/// </remarks>
internal static class ResultFailure<TResult>
{
    private static Func<IEnumerable<Error>, TResult>? _create;

    /// <summary>Creates the failure result carrying <paramref name="errors"/>.</summary>
    /// <param name="errors">The errors the failure carries.</param>
    /// <returns>A failed <typeparamref name="TResult"/>.</returns>
    internal static TResult From(IEnumerable<Error> errors) =>
        (_create ??= ResultFailureFactory.Build<TResult>())(errors);
}
