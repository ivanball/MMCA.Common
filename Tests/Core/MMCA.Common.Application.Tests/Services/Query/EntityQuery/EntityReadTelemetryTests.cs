using System.Diagnostics.Metrics;
using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.Application.Tests.Services.Query.EntityQuery;

/// <summary>
/// A generic read reports its duration once, under its own name and with the outcomes a query handler
/// uses, and reports nothing when a handler that is already measured asked for it.
/// </summary>
public sealed class EntityReadTelemetryTests
{
    private readonly Mock<IReadRepository<TelemetryRow, int>> _repository = new();
    private readonly EntityQueryService<TelemetryRow, TelemetryRowDTO, int> _sut;

    public EntityReadTelemetryTests()
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.GetReadRepository<TelemetryRow, int>()).Returns(_repository.Object);
        _sut = new EntityQueryService<TelemetryRow, TelemetryRowDTO, int>(
            unitOfWork.Object,
            Mock.Of<INavigationMetadataProvider>(p => p.BuildIncludes<TelemetryRow>(It.IsAny<bool>(), It.IsAny<bool>()) == new NavigationMetadata()),
            Mock.Of<IEntityQueryPipeline>(),
            Mock.Of<IEntityDTOMapper<TelemetryRow, TelemetryRowDTO, int>>(),
            Mock.Of<INavigationPopulator<TelemetryRow>>());
    }

    [Fact]
    public async Task ASuccessfulRead_IsMeasuredOnceUnderItsName()
    {
        _repository.Setup(r => r.GetAllForLookupAsync("Name", null, false, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        (await MeasureAsync(() => _sut.GetAllForLookupAsync("Name")))
            .Should().Equal(("read:TelemetryRow.Lookup", "completed"));
    }

    [Fact]
    public async Task ARefusedRead_IsMeasuredAsFailed() =>
        (await MeasureAsync(() => _sut.GetAllAsync(new() { SortColumn = "Nope" })))
            .Should().Equal(("read:TelemetryRow.List", "failed"));

    [Fact]
    public async Task AReadThatThrows_IsMeasuredAsAnException_AndRethrows()
    {
        _repository.Setup(r => r.GetByIdAsync(1, It.IsAny<IEnumerable<string>>(), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));

        (await MeasureAsync(async () => await FluentActions
                .Awaiting(() => _sut.GetByIdAsync(new() { Id = 1 })).Should().ThrowAsync<InvalidOperationException>()))
            .Should().Equal(("read:TelemetryRow.ById", "exception"));
    }

    [Fact]
    public async Task AReadTheCallerCancelled_IsNotCountedAsAnException()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _repository.Setup(r => r.GetByIdAsync(1, It.IsAny<IEnumerable<string>>(), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        (await MeasureAsync(async () => await FluentActions
                .Awaiting(() => _sut.GetByIdAsync(new() { Id = 1 }, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>()))
            .Should().Equal(("read:TelemetryRow.ById", "cancelled"));
    }

    [Fact]
    public async Task AReadInsideAHandler_IsLeftToTheHandlersOwnMeasurement()
    {
        using var handler = QueryTagScope.Begin("GetRowsQuery");

        (await MeasureAsync(() => _sut.GetAllAsync(new() { SortColumn = "Nope" }))).Should().BeEmpty();

        QueryTagScope.Current.Should().Be("GetRowsQuery");
    }

    [Fact]
    public async Task TheName_IsGoneOnceTheReadIsOver()
    {
        await _sut.GetAllAsync(new() { SortColumn = "Nope" });

        QueryTagScope.Current.Should().BeNull();
    }

    private static async Task<List<(string Query, string Outcome)>> MeasureAsync(Func<Task> read)
    {
        var gate = new Lock();
        List<(string Query, string Outcome)> measured = [];
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (string.Equals(instrument.Meter.Name, "MMCA.Common.Cqrs", StringComparison.Ordinal)
                    && string.Equals(instrument.Name, "cqrs.query.duration", StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            var values = tags.ToArray().ToDictionary(t => t.Key, t => $"{t.Value}", StringComparer.Ordinal);
            if (values["query"].Contains(nameof(TelemetryRow), StringComparison.Ordinal))
            {
                lock (gate)
                {
                    measured.Add((values["query"], values["outcome"]));
                }
            }
        });
        listener.Start();

        await read();

        return measured;
    }

    public sealed class TelemetryRow : AuditableBaseEntity<int>
    {
        public string Name { get; init; } = string.Empty;
    }

    public sealed record TelemetryRowDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public string Name { get; init; } = string.Empty;
    }
}
