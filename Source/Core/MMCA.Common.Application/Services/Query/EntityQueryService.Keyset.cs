using System.Globalization;
using MMCA.Common.Application.Services.Filtering;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;

namespace MMCA.Common.Application.Services.Query;

/// <content>
/// The keyset read's request handling: validation of the sort column and the filter dictionary, and
/// the translation of both from DTO names to the entity property paths the repository reads.
/// </content>
public partial class EntityQueryService<TEntity, TEntityDTO, TIdentifierType>
{
    /// <summary>
    /// Validates a keyset request's sort column and filters through the very calls the list read
    /// makes, so a filter refused by the paged read is refused here with the same errors.
    /// </summary>
    private Result ValidateKeysetRequest(KeysetPageRequest request) =>
        Result.Combine(
            QueryFieldService.ValidateSortColumn<TEntity>(request.SortColumn, PropertyMap, FieldContract),
            QueryFilterService.ValidateFilters<TEntity>(ToFilterDictionary(request.Filters), PropertyMap, FieldContract));

    /// <summary>
    /// Rewrites a validated keyset request in entity terms: a sort column or filter key found in
    /// <see cref="DTOToEntityPropertyMap"/> is replaced by its entity value. A request with no mapped
    /// sort column and no filters is returned unchanged.
    /// </summary>
    /// <remarks>
    /// Each filter key becomes the entity path aliased by its position (<c>Category.Name~0</c>,
    /// <see cref="QueryFilterKeys"/>), so two DTO keys that map onto one path both apply (ANDed)
    /// rather than one overwriting the other. The repository resolves the path before the alias.
    /// </remarks>
    private KeysetPageRequest ToEntityKeysetRequest(KeysetPageRequest request)
    {
        var entityRequest = request;
        if (!string.IsNullOrWhiteSpace(request.SortColumn)
            && PropertyMap.TryGetValue(request.SortColumn.Trim(), out var entitySortColumn))
        {
            entityRequest = entityRequest with { SortColumn = entitySortColumn };
        }

        if (request.Filters is not { Count: > 0 } filters)
            return entityRequest;

        var entityFilters = new Dictionary<string, (string Operator, string Value)>(filters.Count, StringComparer.Ordinal);
        foreach (var (key, filter) in filters)
        {
            var property = QueryFilterKeys.PropertyOf(key);
            var path = PropertyMap.TryGetValue(property, out var mapped) ? mapped : property;
            entityFilters.Add(QueryFilterKeys.Alias(path, entityFilters.Count.ToString(CultureInfo.InvariantCulture)), filter);
        }

        return entityRequest with { Filters = entityFilters };
    }

    /// <summary>The filter dictionary in the shape <see cref="QueryFilterService"/> takes.</summary>
    private static Dictionary<string, (string Operator, string Value)>? ToFilterDictionary(
        IReadOnlyDictionary<string, (string Operator, string Value)>? filters) =>
        filters switch
        {
            null => null,
            Dictionary<string, (string Operator, string Value)> dictionary => dictionary,
            _ => filters.ToDictionary(),
        };
}
