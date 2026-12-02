using FluentValidation;
using MMCA.Common.Application.Extensions;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// The validation pass shared by <see cref="ValidatingCommandDecorator{TCommand, TResult}"/> and
/// <see cref="ValidatingQueryDecorator{TQuery, TResult}"/>, so the two cannot drift.
/// </summary>
internal static class ValidationGate
{
    /// <summary>
    /// Runs every validator against <paramref name="request"/> and collects the failures.
    /// </summary>
    /// <typeparam name="TRequest">The command or query type.</typeparam>
    /// <param name="request">The command or query.</param>
    /// <param name="validators">The validators registered for <typeparamref name="TRequest"/>.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The errors, or <see langword="null"/> when every validator passed.</returns>
    internal static async Task<List<Error>?> ValidateAsync<TRequest>(
        TRequest request,
        IValidator<TRequest>[] validators,
        CancellationToken cancellationToken)
    {
        // Sequential on purpose: a validator is free to reach the database through a scoped
        // repository, and a DbContext is not thread-safe, so running the set concurrently would
        // trade a correctness guarantee for a saving measured in microseconds.
        List<Error>? errors = null;
        foreach (var validator in validators)
        {
            var validationResult = await validator.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
            if (validationResult.IsValid)
            {
                continue;
            }

            errors ??= [];
            errors.AddRange(ValidationFailureExtensions.ToGateErrors(
                validationResult,
                typeof(TRequest).Name,
                RequestShape<TRequest>.WrapsRequest));
        }

        return errors;
    }

    /// <summary>
    /// Whether <typeparamref name="T"/> embeds a request DTO through
    /// <see cref="ICommandWithRequest{TRequest}"/>. Every validator over such a command (the
    /// framework bridge and an explicit command validator that nests the request validator alike)
    /// reports request properties under a <c>Request.</c> path, which the synthesized wire code drops
    /// so a rule answers under one code whichever validator ran it. Computed once per type.
    /// </summary>
    /// <typeparam name="T">The command or query type.</typeparam>
    private static class RequestShape<T>
    {
        internal static readonly bool WrapsRequest = Array.Exists(
            typeof(T).GetInterfaces(),
            i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommandWithRequest<>));
    }
}
