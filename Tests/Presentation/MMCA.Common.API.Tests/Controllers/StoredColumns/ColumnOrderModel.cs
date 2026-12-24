using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Controllers;
using MMCA.Common.API.Pagination;
using MMCA.Common.API.Tests.Identifiers;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure;
using MMCA.Common.Infrastructure.Persistence.Configuration;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Shared.DTOs;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.API.Tests.Controllers.StoredColumns;

/// <summary>
/// An order with one member of every kind a client can name: stored as a column, stored inside a value
/// object, and not stored at all (calculated, ignored, a collection, a whole owned value object).
/// </summary>
public sealed class ColumnOrder : AuditableAggregateRootEntity<int>
{
    private readonly List<ColumnOrderLine> _lines = [];
#pragma warning disable IDE0032 // The explicit field is the case under test: a stored member with no setter
    private string _reference = string.Empty;
#pragma warning restore IDE0032

    public string Title { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    /// <summary>Gets the reference: no setter, yet stored, because the mapping names its field.</summary>
    public string Reference => _reference;

    public int Quantity { get; set; }

    public int UnitPrice { get; set; }

    public int? CustomerId { get; set; }

    /// <summary>Gets or sets a strongly typed identifier (ADR-115), stored as its primitive.</summary>
    public ProbeOrderId ParentId { get; set; }

    /// <summary>Gets or sets a value object stored in one column through a conversion.</summary>
    public required Email Contact { get; set; }

    /// <summary>Gets or sets a value object stored as several columns, so the whole of it is no column.</summary>
    public required Address ShipTo { get; set; }

    /// <summary>Gets or sets a settable property the mapping ignores.</summary>
    public string Note { get; set; } = string.Empty;

    /// <summary>Gets the calculated total.</summary>
    public int Subtotal => Quantity * UnitPrice;

    /// <summary>Gets a value indicating whether the order has no customer (calculated).</summary>
    public bool IsGuest => CustomerId is null;

    /// <summary>Gets the calculated label; the service maps the same name to an expression for sorting and filtering.</summary>
    public string FullLabel => Title + " " + Code;

    public IReadOnlyCollection<ColumnOrderLine> OrderLines => _lines;

    public void SetReference(string reference) => _reference = reference;

    public void AddLine(ColumnOrderLine line) => _lines.Add(line);
}

/// <summary>A line of a <see cref="ColumnOrder"/>.</summary>
public sealed class ColumnOrderLine : AuditableBaseEntity<int>
{
    public int OrderId { get; set; }
}

/// <summary>The response contract: every name here is one a client may sort, filter or look up by.</summary>
public sealed record ColumnOrderDTO : IBaseDTO<int>
{
    public required int Id { get; init; }

    public string Title { get; init; } = string.Empty;

    public string Reference { get; init; } = string.Empty;

    public int Quantity { get; init; }

    public ProbeOrderId ParentId { get; init; }

    public string Contact { get; init; } = string.Empty;

    /// <summary>Gets the city, which the service maps to a member of the owned address.</summary>
    public string? City { get; init; }

    public Address? ShipTo { get; init; }

    public string Note { get; init; } = string.Empty;

    public int Subtotal { get; init; }

    public bool IsGuest { get; init; }

    public string FullLabel { get; init; } = string.Empty;

    public IReadOnlyList<int> OrderLines { get; init; } = [];

    /// <summary>Gets a value only the response has. It is the unknown column the other refusals are compared with.</summary>
    public string Unknown { get; init; } = string.Empty;
}

/// <summary>Maps the order to its response shape.</summary>
internal sealed class ColumnOrderMapper : IEntityDTOMapper<ColumnOrder, ColumnOrderDTO, int>
{
    public ColumnOrderDTO MapToDTO(ColumnOrder entity) =>
        new()
        {
            Id = entity.Id,
            Title = entity.Title,
            Reference = entity.Reference,
            Quantity = entity.Quantity,
            ParentId = entity.ParentId,
            Contact = entity.Contact.Value,
            City = entity.ShipTo.City,
            ShipTo = entity.ShipTo,
            Note = entity.Note,
            Subtotal = entity.Subtotal,
            IsGuest = entity.IsGuest,
            FullLabel = entity.FullLabel,
            OrderLines = [.. entity.OrderLines.Select(l => l.Id)],
        };
}

/// <summary>
/// The query service with a server-written map: a path into a value object, and an expression under the
/// name of a calculated member (what a speaker's full name is in a real app).
/// </summary>
internal sealed class ColumnOrderQueryService(
    IUnitOfWork unitOfWork,
    INavigationMetadataProvider navigationMetadataProvider,
    IEntityQueryPipeline queryPipeline,
    IEntityDTOMapper<ColumnOrder, ColumnOrderDTO, int> dtoMapper,
    INavigationPopulator<ColumnOrder> navigationPopulator)
    : EntityQueryService<ColumnOrder, ColumnOrderDTO, int>(unitOfWork, navigationMetadataProvider, queryPipeline, dtoMapper, navigationPopulator)
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["City"] = "ShipTo.City",
        ["FullLabel"] = "(Title + \" \" + Code)",
    };

    protected override IReadOnlyDictionary<string, string> DTOToEntityPropertyMap => Map;
}

/// <summary>A controller with every read turned on: paged, export, lookup and cursor.</summary>
[SupportsCursorPaging]
public sealed class ColumnOrdersController(
    IEntityQueryService<ColumnOrder, ColumnOrderDTO, int> queryService,
    ILogger<EntityControllerBase<ColumnOrder, ColumnOrderDTO, int>> logger)
    : EntityControllerBase<ColumnOrder, ColumnOrderDTO, int>(queryService, logger)
{
    protected override bool AllowUnscopedExport => true;
}

[UseDatabase("Default")]
internal sealed class ColumnOrderConfiguration : EntityTypeConfigurationSqlite<ColumnOrder, int>
{
    public override void Configure(EntityTypeBuilder<ColumnOrder> builder)
    {
        base.Configure(builder);

        builder.Property(o => o.Id).ValueGeneratedNever();
        builder.Property(o => o.Reference).HasField("_reference");
        // Explicit, because other hosts in this assembly scan these configurations without the id convention.
        builder.Property(o => o.ParentId).HasConversion(id => id.Value, value => ProbeOrderId.From(value));
        builder.Property(o => o.Contact).HasConversion(new EmailValueConverter());
        builder.OwnsAddress(o => o.ShipTo);
        builder.Ignore(o => o.Note);
        builder.HasMany(o => o.OrderLines).WithOne().HasForeignKey(l => l.OrderId);
        builder.Navigation(o => o.OrderLines).HasField("_lines");
    }
}

[UseDatabase("Default")]
internal sealed class ColumnOrderLineConfiguration : EntityTypeConfigurationSqlite<ColumnOrderLine, int>
{
    public override void Configure(EntityTypeBuilder<ColumnOrderLine> builder)
    {
        base.Configure(builder);
        builder.Property(l => l.Id).ValueGeneratedNever();
    }
}
