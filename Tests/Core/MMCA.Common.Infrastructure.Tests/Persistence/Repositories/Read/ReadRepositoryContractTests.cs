using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Repositories.Read;

/// <summary>
/// Pins two choices a caller of the read contract must not be able to miss: there is one raw query,
/// and it never tracks; and a by-id read with includes says out loud whether it tracks.
/// </summary>
public sealed class ReadRepositoryContractTests
{
    [Fact]
    public void OneRawQueryIsExposed_AndItDoesNotTrack() =>
        typeof(IReadRepository<,>).GetProperties()
            .Where(p => p.PropertyType.Name == typeof(IQueryable<>).Name)
            .Select(p => p.Name)
            .Should().Equal("TableNoTracking");

    [Fact]
    public void AByIdReadWithIncludes_MustStateWhetherItTracks()
    {
        var tracking = typeof(IEntityReader<,>).GetMethods()
            .Where(m => m.Name == "GetByIdAsync")
            .SelectMany(m => m.GetParameters())
            .Where(p => p.Name == "asTracking")
            .Should().ContainSingle().Subject;

        tracking.HasDefaultValue.Should().BeFalse(
            "a forgotten argument would quietly drop every change made to the loaded entity");
    }
}
