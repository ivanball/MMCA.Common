using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

namespace MMCA.Common.LoadTests.Support;

/// <summary>
/// The database engine one run of the tier measures, chosen by <c>MMCA_LOAD_ENGINE</c>
/// (<c>sqlite</c>, the default; <c>sqlserver</c>; <c>postgresql</c>), plus the floors and ceilings
/// that engine is held to. One process measures one engine: the workflow runs the tier once per
/// engine, so the numbers of one engine never share a CPU or a disk with another's.
/// </summary>
/// <remarks>
/// SQLite admits one writer at a time, so its outbox number cannot show the contention a server
/// engine sees; the SQL Server and PostgreSQL runs drive the same scenarios through the shipped
/// <c>SQLServerDbContext</c> and <c>PostgreSQLDbContext</c> against a real server in a container
/// (<see cref="LoadDatabaseServer"/>, the images of the <c>sqlserver-integration</c> and
/// <c>postgresql-integration</c> tiers).
/// </remarks>
internal static class LoadEngine
{
    /// <summary>The environment variable that selects the engine.</summary>
    public const string EnvironmentVariable = "MMCA_LOAD_ENGINE";

    // SQLite: measured locally (i9-14900K, Windows, Release build, 2026-10-01) over 25 runs; every
    // number is about 3x the worst run (1/3 of it for the throughput floor).
    // Outbox 1,792 / 1,775 / 1,783 msg/s on the three reference runs, worst 1,564.
    // First page 8.52 / 8.69 / 8.77 ms, worst 9.61. Deep page 13.36 / 14.19 / 13.87 ms, worst 14.86.
    // Filtered+sorted 20.00 / 20.43 / 19.97 ms, worst 21.13. 50 concurrent reads p95 239.22 /
    // 229.48 / 220.78 ms, worst 244.31.
    private static readonly LoadFloors SqliteFloors = new(
        MinMessagesPerSecond: 500,
        FirstPageCeilingMs: 30,
        DeepPageCeilingMs: 45,
        FilteredSortedCeilingMs: 65,
        ConcurrentP95CeilingMs: 750);

    // SQL Server and PostgreSQL: from ONE measured local run each (same box, Release build,
    // 2026-12-07, Docker Desktop on WSL2, the ci.yml tier images), not a 25-run sample, so each number
    // carries about 4x headroom (a quarter of the run for the throughput floor) instead of the
    // SQLite 3x. A server engine pays a network round trip per statement that the in-process SQLite
    // driver does not, so a slower absolute number than SQLite's is expected, not a regression.
    // Re-derive them from the uploaded weekly results once a few runs exist (each JSON carries every
    // number next to the threshold it was checked against).
    // SQL Server: outbox 770.66 msg/s; first page 13.75 ms, deep page 32.26 ms, filtered+sorted
    // 81.00 ms; 50 concurrent reads p95 395.15 ms.
    private static readonly LoadFloors SqlServerFloors = new(
        MinMessagesPerSecond: 190,
        FirstPageCeilingMs: 55,
        DeepPageCeilingMs: 130,
        FilteredSortedCeilingMs: 325,
        ConcurrentP95CeilingMs: 1_600);

    // PostgreSQL: outbox 2,516.19 msg/s; first page 8.19 ms, deep page 36.98 ms, filtered+sorted
    // 16.44 ms; 50 concurrent reads p95 130.84 ms.
    private static readonly LoadFloors PostgreSqlFloors = new(
        MinMessagesPerSecond: 600,
        FirstPageCeilingMs: 35,
        DeepPageCeilingMs: 150,
        FilteredSortedCeilingMs: 70,
        ConcurrentP95CeilingMs: 550);

    /// <summary>Gets the engine this process measures.</summary>
    public static DataSource Current { get; } = Parse(Environment.GetEnvironmentVariable(EnvironmentVariable));

    /// <summary>Gets the lower-case engine name used in result file names and summaries.</summary>
    public static string Name => Current switch
    {
        DataSource.SQLServer => "sqlserver",
        DataSource.PostgreSQL => "postgresql",
        DataSource.Sqlite => "sqlite",
        DataSource.CosmosDB => throw new InvalidOperationException("The load tier does not run on Cosmos DB."),
        _ => throw new InvalidOperationException($"Unknown engine {Current}."),
    };

    /// <summary>Gets the floors and ceilings for <see cref="Current"/>.</summary>
    public static LoadFloors Floors => Current switch
    {
        DataSource.SQLServer => SqlServerFloors,
        DataSource.PostgreSQL => PostgreSqlFloors,
        DataSource.Sqlite => SqliteFloors,
        DataSource.CosmosDB => throw new InvalidOperationException("The load tier does not run on Cosmos DB."),
        _ => throw new InvalidOperationException($"Unknown engine {Current}."),
    };

    private static DataSource Parse(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        null or "" or "SQLITE" => DataSource.Sqlite,
        "SQLSERVER" => DataSource.SQLServer,
        "POSTGRESQL" => DataSource.PostgreSQL,
        _ => throw new InvalidOperationException(
            $"{EnvironmentVariable}='{value}' is not a load-tier engine. Use sqlite, sqlserver or postgresql."),
    };
}

/// <summary>The thresholds one engine is held to.</summary>
/// <param name="MinMessagesPerSecond">Floor on outbox messages dispatched per second over the dispatch window.</param>
/// <param name="FirstPageCeilingMs">Median latency ceiling of the first-page read.</param>
/// <param name="DeepPageCeilingMs">Median latency ceiling of the deep-page read.</param>
/// <param name="FilteredSortedCeilingMs">Median latency ceiling of the filtered and sorted read.</param>
/// <param name="ConcurrentP95CeilingMs">p95 latency ceiling across 50 concurrent paged reads.</param>
internal sealed record LoadFloors(
    double MinMessagesPerSecond,
    double FirstPageCeilingMs,
    double DeepPageCeilingMs,
    double FilteredSortedCeilingMs,
    double ConcurrentP95CeilingMs);
