using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Repositories;
using MMCA.Common.Shared.DTOs;
using MMCA.Common.Shared.ValueObjects.Contact;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Repositories;

/// <summary>
/// A <c>fields=</c> read against a real provider (SQLite), through the real query service, pipeline
/// and repository, for an entity EF builds through a parameterized constructor and whose mapper
/// reads an owned value object.
/// </summary>
public sealed class FieldShapingQueryTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public FieldShapingQueryTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task List_AFieldSubset_ReturnsThatFieldOnly()
    {
        await using var context = await SeedAsync();

        var result = await CreateQueryService(context).GetAllAsync(new() { Fields = "Name" });

        result.IsSuccess.Should().BeTrue();
        var row = result.Value!.Items.Cast<IDictionary<string, object?>>().Should().ContainSingle().Subject;
        row.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("name", "Ada"));
    }

    [Fact]
    public async Task ById_AFieldSubset_ReturnsThatFieldOnly()
    {
        await using var context = await SeedAsync();

        var result = await CreateQueryService(context).GetByIdAsync(new() { Id = 1, Fields = "Email" });

        result.IsSuccess.Should().BeTrue();
        var row = result.Value.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
        row.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("email", "ada@example.com"));
    }

    private async Task<ShapedContext> SeedAsync()
    {
        var options = new DbContextOptionsBuilder<ShapedContext>().UseSqlite(_connection).Options;
        await using (var seed = new ShapedContext(options))
        {
            await seed.Database.EnsureCreatedAsync();
            seed.Add(new Contact("Ada") { Id = 1, Email = Email.Create("ada@example.com").Value! });
            await seed.SaveChangesAsync();
        }

        return new ShapedContext(options);
    }

    private static EntityQueryService<Contact, ContactDTO, int> CreateQueryService(ShapedContext context)
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.GetReadRepository<Contact, int>())
            .Returns(new EFReadRepository<Contact, int>(context));

        var navigationMetadataProvider = new Mock<INavigationMetadataProvider>();
        navigationMetadataProvider
            .Setup(p => p.BuildIncludes<Contact>(It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(new NavigationMetadata());

        return new EntityQueryService<Contact, ContactDTO, int>(
            unitOfWork.Object,
            navigationMetadataProvider.Object,
            new EntityQueryPipeline(new EFQueryableExecutor()),
            new ContactMapper(),
            Mock.Of<INavigationPopulator<Contact>>());
    }

    /// <summary>No parameterless constructor, plus an owned value object.</summary>
    public sealed class Contact(string name) : AuditableBaseEntity<int>
    {
        public string Name { get; private set; } = name;

        public required Email Email { get; set; }
    }

    public sealed class ContactDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public string Name { get; init; } = string.Empty;

        public string Email { get; init; } = string.Empty;
    }

    private sealed class ContactMapper : IEntityDTOMapper<Contact, ContactDTO, int>
    {
        public ContactDTO MapToDTO(Contact entity) =>
            new() { Id = entity.Id, Name = entity.Name, Email = entity.Email.Value };

        public IReadOnlyCollection<ContactDTO> MapToDTOs(IReadOnlyCollection<Contact> entityCollection) =>
            [.. entityCollection.Select(MapToDTO)];
    }

    private sealed class ShapedContext(DbContextOptions<ShapedContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Contact>(contact =>
            {
                contact.Property(c => c.Id).ValueGeneratedNever();
                contact.Ignore(c => c.RowVersion);
                contact.OwnsOne(c => c.Email, email => email.Property(e => e.Value));
                contact.Navigation(c => c.Email).IsRequired();
            });
    }
}
