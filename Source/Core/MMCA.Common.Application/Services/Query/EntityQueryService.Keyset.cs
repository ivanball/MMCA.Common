using System.Globalization;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Filtering;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.Shared.Time;

namespace MMCA.Common.Application.Services.Query;

/// <content>
/// The keyset reads (the page by cursor and the change feed) and their request handling: validation of
/// the sort column and the filter dictionary, and the translation of both from DTO names to the entity
/// property paths the repository reads. The validation is the list read's too.
/// </content>
public partial class EntityQueryService<TEntity, TEntityDTO, TIdentifierType>
{
    /// <inheritdoc />
    /// <remarks>
    /// The sort column is validated as the list read validates it (one name, resolved through
    /// <see cref="DTOToEntityPropertyMap"/>, <see cref="FieldContract"/> and the entity's properties) and
    /// a name found in <see cref="DTOToEntityPropertyMap"/> is replaced by its entity value before the
    /// repository runs; a mapped navigation path is refused there as <c>Error.InvalidEntityField</c>.
    /// The filters are validated by the list read's own call and re-keyed to entity property paths
    /// (<see cref="ToEntityKeysetRequest"/>). Rows are mapped with <see cref="DTOMapper"/> in repository order.
    /// </remarks>
    public virtual Task<Result<KeysetCollectionResult<TEntityDTO>>> GetPageByCursorAsync(
        KeysetPageRequest request,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        CancellationToken cancellationToken = default)
        => MeasureAsync("Cursor", () => ReadPageByCursorAsync(request, specification, cancellationToken), cancellationToken);

    private async Task<Result<KeysetCollectionResult<TEntityDTO>>> ReadPageByCursorAsync(
        KeysetPageRequest request,
        ISpecification<TEntity, TIdentifierType>? specification,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validation = ValidateKeysetRequest(request);
        if (validation.IsFailure)
        {
            return Result.Failure<KeysetCollectionResult<TEntityDTO>>(
                [.. validation.Errors.Select(e => e with
                {
                    Source = nameof(GetPageByCursorAsync),
                    Target = typeof(TEntity).Name,
                })
                ]);
        }

        var entityRequest = ToEntityKeysetRequest(request);
        var page = await Repository.GetPageByCursorAsync(entityRequest, specification, cancellationToken).ConfigureAwait(false);
        if (!page.TryGetValue(out var entities))
            return Result.Failure<KeysetCollectionResult<TEntityDTO>>(page.Errors);

        return Result.Success(new KeysetCollectionResult<TEntityDTO>(DTOMapper.MapToDTOs([.. entities.Items]), entities.NextCursor));
    }

    /// <inheritdoc />
    /// <remarks>
    /// One keyset read over <c>LastModifiedOn</c> ascending (<c>Id</c> as tie-break) through a
    /// specification that lifts the soft-delete filter only, so the tenant filter stays in force. A
    /// soft-deleted row is reported as a tombstone and never mapped, so none of its fields leave the
    /// service; a live row carries its <see cref="DTOMapper"/> DTO. <c>ChangedOn</c> is
    /// <c>LastModifiedOn</c>, else <c>CreatedOn</c>.
    /// </remarks>
    public virtual Task<Result<KeysetCollectionResult<EntityChange<TEntityDTO, TIdentifierType>>>> GetChangesSinceAsync(
        DateTime? since,
        string? cursor,
        int pageSize,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        CancellationToken cancellationToken = default)
        => MeasureAsync("Changes", () => ReadChangesSinceAsync(since, cursor, pageSize, specification, cancellationToken), cancellationToken);

    private async Task<Result<KeysetCollectionResult<EntityChange<TEntityDTO, TIdentifierType>>>> ReadChangesSinceAsync(
        DateTime? since,
        string? cursor,
        int pageSize,
        ISpecification<TEntity, TIdentifierType>? specification,
        CancellationToken cancellationToken)
    {
        var feedSpecification = new ChangeFeedSpecification<TEntity, TIdentifierType>(since.AsUtc(), specification);
        var request = new KeysetPageRequest(
            pageSize,
            nameof(AuditableBaseEntity<>.LastModifiedOn),
            descending: false,
            cursor);

        var page = await Repository.GetPageByCursorAsync(request, feedSpecification, cancellationToken).ConfigureAwait(false);
        if (!page.TryGetValue(out var entities))
            return Result.Failure<KeysetCollectionResult<EntityChange<TEntityDTO, TIdentifierType>>>(page.Errors);

        var rows = entities.Items.ToList();

        // Only live rows are mapped, in page order; the mapper returns them in the order given.
        var liveDtos = new Queue<TEntityDTO>(DTOMapper.MapToDTOs([.. rows.Where(e => !e.IsDeleted)]));

        var changes = rows
            .Select(row => new EntityChange<TEntityDTO, TIdentifierType>
            {
                Id = row.Id,
                IsDeleted = row.IsDeleted,
                ChangedOn = row.LastModifiedOn ?? row.CreatedOn,
                Item = row.IsDeleted ? default : liveDtos.Dequeue(),
            })
            .ToList();

        return Result.Success(new KeysetCollectionResult<EntityChange<TEntityDTO, TIdentifierType>>(changes, entities.NextCursor));
    }

    /// <summary>
    /// Validates a keyset request's sort column and filters through the very calls the list read
    /// makes, so a filter refused by the paged read is refused here with the same errors.
    /// </summary>
    private Result ValidateKeysetRequest(KeysetPageRequest request) =>
        Result.Combine(
            ValidateSortColumn(request.SortColumn),
            ValidateFilters(ToFilterDictionary(request.Filters)));

    /// <summary>
    /// Validates a client's sort column: one name, part of <see cref="FieldContract"/>, and stored by
    /// the database. An entry of <see cref="DTOToEntityPropertyMap"/> is server-written and trusted.
    /// </summary>
    private Result ValidateSortColumn(string? sortColumn)
    {
        var validation = QueryFieldService.ValidateSortColumn<TEntity>(sortColumn, PropertyMap, FieldContract);
        return string.IsNullOrWhiteSpace(sortColumn) || PropertyMap.ContainsKey(sortColumn.Trim())
            ? validation
            : RequireColumn(sortColumn.Trim(), validation);
    }

    /// <summary>
    /// Adds the refusal of a member the database does not store (calculated, ignored, a collection, a
    /// whole owned value object) to a name that is valid otherwise. No query can be translated for it
    /// and the caller named it, so it is the error of an unknown field, not a server error. A
    /// repository that does not know (<see cref="IReadRepository{TEntity, TIdentifierType}.HasNoColumn"/>)
    /// refuses nothing.
    /// </summary>
    private Result RequireColumn(string property, Result validation) =>
        validation.IsSuccess && Repository.HasNoColumn(property)
            ? Result.Failure(Error.InvalidEntityField with
            {
                Message = $"Field '{property}' of type '{typeof(TEntity).Name}' is not stored in the database, so it cannot be queried.",
                Target = typeof(TEntity).Name,
            })
            : validation;

    /// <summary>
    /// Validates a client's filters. A filter on a member the database does not store gets the error of
    /// an unknown property, and only that one; the other filters are validated as usual. The repository is
    /// asked only about a name the contract admits: any other is refused without it.
    /// </summary>
    private Result ValidateFilters(Dictionary<string, (string Operator, string Value)>? filters)
    {
        // Over the cap the request is refused as a whole, before any name is resolved.
        if (filters is null or { Count: 0 or > QueryFilterService.MaxFilters })
            return QueryFilterService.ValidateFilters<TEntity>(filters, PropertyMap, FieldContract);

        var stored = new Dictionary<string, (string Operator, string Value)>(filters.Count, StringComparer.Ordinal);
        List<Error> errors = [];
        foreach (var (key, filter) in filters)
        {
            var property = QueryFilterKeys.PropertyOf(key);
            if (PropertyMap.ContainsKey(property)
                || FieldContract?.AllowsClientKey(property) == false
                || !Repository.HasNoColumn(property))
            {
                stored.Add(key, filter);
                continue;
            }

            errors.Add(Error.Validation(
                "Filter.Property.NotFound",
                $"Filter property '{property}' is not filterable on type '{typeof(TEntity).Name}'.",
                source: nameof(ValidateFilters),
                target: typeof(TEntity).Name));
        }

        errors.AddRange(QueryFilterService.ValidateFilters<TEntity>(stored, PropertyMap, FieldContract).Errors);
        return errors.Count == 0 ? Result.Success() : Result.Failure(errors);
    }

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
