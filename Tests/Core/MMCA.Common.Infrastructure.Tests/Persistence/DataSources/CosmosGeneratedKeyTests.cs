using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;

namespace MMCA.Common.Infrastructure.Tests.Persistence.DataSources;

/// <summary>
/// Cosmos DB has no server-generated keys, and a client-side int counter cannot be unique across
/// instances or restarts, so the Cosmos engine refuses a generated key at model build, naming the
/// entity, rather than handing out colliding ids at run time.
/// </summary>
public sealed class CosmosGeneratedKeyTests
{
    [Fact]
    public void ModelBuild_WithAGeneratedIntKeyOnACosmosEntity_ThrowsNamingTheEntity()
    {
        var engine = new CosmosDataSourceEngine();

        var act = () => new ModelBuilder().Entity<CosmosGeneratedIdWidget>(
            builder => engine.ApplyKeyAndTableMapping<CosmosGeneratedIdWidget, int>(builder));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(nameof(CosmosGeneratedIdWidget));
    }

    [Fact]
    public void ModelBuild_WithAnAssignedKeyOnACosmosEntity_MapsTheKeyAsNeverGenerated()
    {
        var engine = new CosmosDataSourceEngine();
        var modelBuilder = new ModelBuilder();

        modelBuilder.Entity<CosmosAssignedIdWidget>(
            builder => engine.ApplyKeyAndTableMapping<CosmosAssignedIdWidget, int>(builder));

        modelBuilder.Model.FindEntityType(typeof(CosmosAssignedIdWidget))!
            .FindProperty(nameof(CosmosAssignedIdWidget.Id))!
            .ValueGenerated.Should().Be(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never);
    }

    [IdValueGenerated]
    public sealed class CosmosGeneratedIdWidget : AuditableAggregateRootEntity<int>;

    public sealed class CosmosAssignedIdWidget : AuditableAggregateRootEntity<int>;
}
