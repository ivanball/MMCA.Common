using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Repositories;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Repositories;

/// <summary>
/// Every generic read names itself in the SQL it sends, so a slow statement in a query store leads back
/// to the entity and the operation. Read off the statements SQLite really received.
/// </summary>
public sealed class GenericReadTagTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly List<string> _statements = [];
    private readonly GadgetContext _context;
    private readonly EntityQueryService<Gadget, GadgetDTO, int> _sut;

    public GenericReadTagTests()
    {
        _connection.Open();
        _context = new GadgetContext(new DbContextOptionsBuilder<GadgetContext>()
            .UseSqlite(_connection)
            .LogTo(_statements.Add, [RelationalEventId.CommandExecuted])
            .Options);
        _context.Database.EnsureCreated();
        _context.AddRange(new Gadget { Id = 1, Name = "a" }, new Gadget { Id = 2, Name = "b" });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
        _statements.Clear();

        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.GetReadRepository<Gadget, int>()).Returns(new EFReadRepository<Gadget, int>(_context));
        var navigations = new Mock<INavigationMetadataProvider>();
        navigations.Setup(p => p.BuildIncludes<Gadget>(It.IsAny<bool>(), It.IsAny<bool>())).Returns(new NavigationMetadata());

        _sut = new EntityQueryService<Gadget, GadgetDTO, int>(
            unitOfWork.Object,
            navigations.Object,
            new EntityQueryPipeline(new EFQueryableExecutor()),
            new GadgetMapper(),
            Mock.Of<INavigationPopulator<Gadget>>());
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Theory]
    [InlineData("List", false)]
    [InlineData("List", true)]
    [InlineData("ById", false)]
    [InlineData("ById", true)]
    [InlineData("Lookup", false)]
    [InlineData("Cursor", false)]
    [InlineData("Cursor", true)]
    [InlineData("Changes", false)]
    public async Task EveryStatement_CarriesTheReadsName(string operation, bool withSpecification)
    {
        await ReadAsync(operation, withSpecification);

        _statements.Should().NotBeEmpty();
        _statements.Should().AllSatisfy(sql => sql.Should().Contain($"handler:read:Gadget.{operation}"));
    }

    [Theory]
    [InlineData("List")]
    [InlineData("ById")]
    [InlineData("Lookup")]
    public async Task InsideAHandler_TheHandlersNameIsKept(string operation)
    {
        using (QueryTagScope.Begin("GetGadgetsQuery"))
        {
            await ReadAsync(operation, withSpecification: false);
        }

        _statements.Should().NotBeEmpty();
        _statements.Should().AllSatisfy(sql => sql.Should().Contain("handler:GetGadgetsQuery").And.NotContain("read:"));
    }

    private async Task ReadAsync(string operation, bool withSpecification)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var specification = withSpecification ? new InlineSpecification<Gadget, int>(g => g.Id > 0) : null;

        Result result = operation switch
        {
            "List" => await _sut.GetAllAsync(new() { Specification = specification, PageNumber = 1, PageSize = 1 }, cancellationToken),
            "ById" => await _sut.GetByIdAsync(new() { Id = 1, Specification = specification }, cancellationToken),
            "Lookup" => await _sut.GetAllForLookupAsync(nameof(GadgetDTO.Name), cancellationToken: cancellationToken),
            "Cursor" => await _sut.GetPageByCursorAsync(new KeysetPageRequest(1), specification, cancellationToken),
            _ => await _sut.GetChangesSinceAsync(since: null, cursor: null, pageSize: 1, cancellationToken: cancellationToken),
        };

        result.IsSuccess.Should().BeTrue();
    }

    public sealed class Gadget : AuditableBaseEntity<int>
    {
        public string Name { get; init; } = string.Empty;
    }

    public sealed record GadgetDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public string Name { get; init; } = string.Empty;
    }

    private sealed class GadgetMapper : IEntityDTOMapper<Gadget, GadgetDTO, int>
    {
        public GadgetDTO MapToDTO(Gadget entity) => new() { Id = entity.Id, Name = entity.Name };

        public IReadOnlyCollection<GadgetDTO> MapToDTOs(IReadOnlyCollection<Gadget> entityCollection) =>
            [.. entityCollection.Select(MapToDTO)];
    }

    private sealed class GadgetContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Gadget>().Property(g => g.Id).ValueGeneratedNever();
    }
}
