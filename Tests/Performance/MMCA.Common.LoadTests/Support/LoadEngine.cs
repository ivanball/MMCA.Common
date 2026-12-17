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
    // Filtered+sorted 20.00 / 20.43 / 19.97 ms, worst 21.13.
    // 50 concurrent reads, p95 over sequential time (2026-12-17): 0.11 / 0.19 locally, 0.09 / 0.09 /
    // 0.10 on the runner. The ceiling is about twice the worst.
    private static readonly LoadFloors SqliteFloors = new(
        MinMessagesPerSecond: 500,
        FirstPageCeilingMs: 30,
        DeepPageCeilingMs: 45,
        FilteredSortedCeilingMs: 65,
        ConcurrentP95RatioCeiling: 0.40);

    // SQL Server and PostgreSQL: from five runs each, one local (same box, Release build, 2026-12-07,
    // Docker Desktop on WSL2) and four on the load-tests.yml runner (ubuntu-latest, 2026-12-13: the
    // weekly run 49066578162 plus dispatched runs 49126889516, 49127183261, 49127419058), all on the
    // ci.yml tier images. Every number is about 3x the worst of the five (1/3 of it for the
    // throughput floor), the SQLite convention. The worst comes from whichever box was slower: the
    // runner for every latency, the local run for both outbox floors. The concurrent reads are held to
    // a ratio instead, because their p95 in milliseconds follows the runner's mood: over the three
    // runner runs of 2026-12-17 (50137569243, 50137629731, 50138142077) it spread 1.8x while the ratio
    // stayed within 0.47 to 0.54. Their ceiling leaves 1.4x over the worst and still fails reads that
    // only queue behind each other (about 0.95). A
    // server engine pays a network round trip per statement that the in-process SQLite driver does
    // not, so a slower absolute number than SQLite's is expected, not a regression. Each uploaded
    // JSON carries every number next to the threshold it was checked against.
    // SQL Server, local then runner: outbox 770.66 / 4,212.87 / 5,310.05 / 5,504.00 / 4,776.30
    // msg/s; first page 13.75 / 21.93 / 15.61 / 13.23 / 18.27 ms; deep page 32.26 / 55.75 / 41.68 /
    // 33.47 / 43.88 ms; filtered+sorted 81.00 / 142.29 / 98.93 / 94.55 / 106.25 ms.
    // Concurrent ratio 0.10 / 0.12 locally, 0.51 / 0.47 / 0.54 on the runner.
    private static readonly LoadFloors SqlServerFloors = new(
        MinMessagesPerSecond: 250,
        FirstPageCeilingMs: 70,
        DeepPageCeilingMs: 170,
        FilteredSortedCeilingMs: 430,
        ConcurrentP95RatioCeiling: 0.75);

    // PostgreSQL, local then runner: outbox 2,516.19 / 2,986.84 / 5,543.91 / 4,783.04 / 5,882.27
    // msg/s; first page 8.19 / 12.06 / 7.42 / 9.01 / 7.64 ms; deep page 36.98 / 74.68 / 37.55 /
    // 53.29 / 43.81 ms; filtered+sorted 16.44 / 26.33 / 17.29 / 24.82 / 20.78 ms.
    // Concurrent ratio 0.10 / 0.06 locally, 0.49 / 0.49 / 0.49 on the runner.
    private static readonly LoadFloors PostgreSqlFloors = new(
        MinMessagesPerSecond: 800,
        FirstPageCeilingMs: 40,
        DeepPageCeilingMs: 225,
        FilteredSortedCeilingMs: 80,
        ConcurrentP95RatioCeiling: 0.75);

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
/// <param name="ConcurrentP95RatioCeiling">
/// Ceiling on the p95 latency of 50 concurrent paged reads, divided by the total time of the same 50
/// reads run one after another. Reads that only queue behind each other score about 0.95.
/// </param>
internal sealed record LoadFloors(
    double MinMessagesPerSecond,
    double FirstPageCeilingMs,
    double DeepPageCeilingMs,
    double FilteredSortedCeilingMs,
    double ConcurrentP95RatioCeiling);
