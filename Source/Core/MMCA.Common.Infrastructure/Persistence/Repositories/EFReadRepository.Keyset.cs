using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using MMCA.Common.Application.Services.Filtering;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Persistence.Repositories;

/// <content>The keyset read's base query: the specification's scope narrowed by the request's filters.</content>
internal partial class EFReadRepository<TEntity, TIdentifierType>
{
    /// <summary>
    /// Builds the query a keyset page is cut from: the specification's criteria (or the plain base
    /// query), then <see cref="KeysetPageRequest.Filters"/>, so the seek predicate and the page size
    /// apply to the narrowed set and every page is a full page of it.
    /// </summary>
    /// <remarks>
    /// The filter keys are entity property paths (the query service rewrites DTO names before it
    /// calls here), so they are resolved against the entity with no DTO map and no response contract.
    /// A filter that does not resolve or parse is a validation failure rather than being dropped:
    /// dropping it would widen the page past what the caller asked for.
    /// </remarks>
    private bool TryFilterKeysetQuery(
        KeysetPageRequest request,
        ISpecification<TEntity, TIdentifierType>? specification,
        out IQueryable<TEntity> query,
        [NotNullWhen(false)] out IReadOnlyList<Error>? errors)
    {
        query = specification is null
            ? BaseQuery(asTracking: false)
            : SpecificationEvaluator.Apply<TEntity, TIdentifierType>(BaseQueryFor(specification), specification, applyShape: false);
        errors = null;

        if (request.Filters is not { Count: > 0 })
            return true;

        var filters = request.Filters.ToDictionary();
        var validation = QueryFilterService.ValidateFilters<TEntity>(filters, ReadOnlyDictionary<string, string>.Empty, fieldContract: null);
        if (validation.IsFailure)
        {
            errors = [.. validation.Errors.Select(e => e with { Source = nameof(GetPageByCursorAsync), Target = typeof(TEntity).Name })];
            return false;
        }

        query = QueryFilterService.ApplyFilters(query, filters, ReadOnlyDictionary<string, string>.Empty, fieldContract: null);
        return true;
    }
}
