using System.Collections.Concurrent;
using System.Globalization;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Middleware;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.SQLServer.Tests.Filtering;
using MMCA.Common.Tests.Shared.Persistence;
using Testcontainers.MsSql;

namespace MMCA.Common.Infrastructure.SQLServer.Tests.Conflicts;

/// <summary>
/// Saves a REAL SQL Server refuses, through the framework's own composition (<c>AddInfrastructure</c>):
/// what the logs hold of a duplicate, a truncated text and a failed conversion, and a unit of work that
/// runs again after a genuine concurrency conflict and a genuine unique violation. The server's error
/// texts are its own, which is the point: the unit tier only has copies of them.
/// <para>
/// In the collection of the enumeration filter tests, which runs after the tier's parallel classes: a
/// further SQL Server beside them would reach the kernel's asynchronous I/O limit.
/// </para>
/// </summary>
[Collection(nameof(EnumerationFilterSqlServerGroup))]
public sealed class SaveConflictSqlServerTests(SaveConflictSqlServerFixture fixture) : IClassFixture<SaveConflictSqlServerFixture>
{
    private const string Withheld = "(withheld)";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADuplicateEmail_LoggedByAnApplicationHandler_NamesTheIndexAndNotTheEmail()
    {
        var email = NewEmail();
        var failure = await SaveDuplicateAsync(email);
        failure.ToString().Should().Contain(email, "the server names the value, so the test is meaningful");
        var logger = fixture.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Shop.RegisterMember");

        logger.LogWarning(failure, "Could not register {Entity}", nameof(ConflictMember));

        AssertNoLineHolds(email);
        var line = fixture.Logs.Lines.Last(entry => entry.Category == "Shop.RegisterMember");
        line.Text.Should().Contain(ConflictMember.EmailIndex)
            .And.Contain(Withheld)
            .And.Contain(typeof(DbUpdateException).FullName!)
            .And.Contain(typeof(SqlException).FullName!);
    }

    [Fact]
    public async Task ADuplicateEmail_LoggedByTheExceptionHandler_NamesTheIndexAndNotTheEmail()
    {
        var email = NewEmail();
        var failure = await SaveDuplicateAsync(email);
        await using var scope = fixture.Services.CreateAsyncScope();
        var handler = ActivatorUtilities.CreateInstance<DbUpdateExceptionHandler>(scope.ServiceProvider);
        var httpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };

        await handler.TryHandleAsync(httpContext, failure, Ct);

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        AssertNoLineHolds(email);
        var line = fixture.Logs.Lines.Last(entry => entry.Category == typeof(DbUpdateExceptionHandler).FullName);
        line.Level.Should().Be(LogLevel.Warning, "the original exception is still recognized as a unique violation");
        line.Text.Should().Contain(ConflictMember.EmailIndex).And.Contain(Withheld);
    }

    // 2628 and 245: the server's own wording of the two other errors that repeat a value.
    [Theory]
    [InlineData(2628, "DECLARE @t TABLE (Email nvarchar(12)); INSERT INTO @t VALUES (N'ada.lovelace@example.invalid')", "ada.lovelace")]
    [InlineData(245, "SELECT CAST(N'ada.lovelace@example.invalid' AS int)", "ada.lovelace@example.invalid")]
    public async Task AnErrorThatRepeatsAValue_IsLoggedWithoutIt(int number, string sql, string value)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var execute = () => command.ExecuteScalarAsync(Ct);
        var failure = (await execute.Should().ThrowAsync<SqlException>()).Which;
        failure.Number.Should().Be(number);
        failure.Message.Should().Contain(value, "the server names the value, so the test is meaningful");
        var category = $"Shop.Import{number.ToString(CultureInfo.InvariantCulture)}";

        fixture.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category).LogError(failure, "Import failed");

        var line = fixture.Logs.Lines.Last(entry => entry.Category == category);
        line.Text.Should().NotContain(value).And.Contain(Withheld).And.Contain(typeof(SqlException).FullName!);
    }

    [Fact]
    public async Task AUnitThatLosesToAnotherWriter_RunsAgainOnTheNewRow()
    {
        var email = NewEmail();
        await InsertAsync(email);
        List<(int Attempt, Exception Exception)> retries = [];
        var attempts = 0;

        var seen = await fixture.Services.GetRequiredService<IConflictRetry>().RunAsync(
            async (services, ct) =>
            {
                var member = await LoadAsync(services, email, ct);
                if (++attempts == 1)
                {
                    await ChangeLabelAsync(email, "first writer", ct);
                }

                var before = member.Label;
                member.Label = $"{before}, second writer";
                await services.GetRequiredService<IUnitOfWork>().SaveChangesAsync(ct);
                return before;
            },
            new ConflictRetryOptions { OnRetry = (attempt, exception) => retries.Add((attempt, exception)) },
            Ct);

        seen.Should().Be("first writer", "the second attempt reads the row again, in a scope of its own");
        attempts.Should().Be(2);
        var retry = retries.Should().ContainSingle().Which;
        retry.Attempt.Should().Be(1);
        retry.Exception.Should().BeOfType<DbUpdateConcurrencyException>();
        (await LabelOfAsync(email)).Should().Be("first writer, second writer");
    }

    [Fact]
    public async Task AUnitThatLosesARaceForAUniqueValue_FindsTheWinnersRow_WhenItRunsAgain()
    {
        var email = NewEmail();
        var attempts = 0;

        var created = await fixture.Services.GetRequiredService<IConflictRetry>().RunAsync(
            async (services, ct) =>
            {
                attempts++;
                var context = SaveConflictSqlServerFixture.Context(services);
                if (await context.Set<ConflictMember>().AnyAsync(member => member.Email == email, ct))
                {
                    return false;
                }

                // Another request registers the same address between the check and the save.
                await InsertAsync(email);
                context.Add(new ConflictMember { Id = default, Email = email });
                await services.GetRequiredService<IUnitOfWork>().SaveChangesAsync(ct);
                return true;
            },
            new ConflictRetryOptions { RetryUniqueViolations = true },
            Ct);

        created.Should().BeFalse();
        attempts.Should().Be(2);
    }

    private static string NewEmail() => $"ada-{Guid.NewGuid():N}@example.invalid";

    private static Task<ConflictMember> LoadAsync(IServiceProvider services, string email, CancellationToken cancellationToken) =>
        SaveConflictSqlServerFixture.Context(services).Set<ConflictMember>().AsTracking()
            .SingleAsync(member => member.Email == email, cancellationToken);

    private void AssertNoLineHolds(string email) =>
        fixture.Logs.Lines.Should().NotContain(
            line => line.Text.Contains(email, StringComparison.Ordinal),
            "no line holds it, those of the framework and of EF Core included");

    private async Task<Exception> SaveDuplicateAsync(string email)
    {
        await InsertAsync(email);
        var act = () => InsertAsync(email);
        return (await act.Should().ThrowAsync<DbUpdateException>()).Which;
    }

    private async Task InsertAsync(string email)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        SaveConflictSqlServerFixture.Context(scope.ServiceProvider).Add(new ConflictMember { Id = default, Email = email });
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(Ct);
    }

    private async Task ChangeLabelAsync(string email, string label, CancellationToken cancellationToken)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        (await LoadAsync(scope.ServiceProvider, email, cancellationToken)).Label = label;
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(cancellationToken);
    }

    private async Task<string?> LabelOfAsync(string email)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        return (await LoadAsync(scope.ServiceProvider, email, Ct)).Label;
    }
}

/// <summary>One SQL Server and one composed host, with every log line captured.</summary>
public sealed class SaveConflictSqlServerFixture : IAsyncLifetime
{
    // Same pinned image as SQLServerPersistenceTests, so the tier moves as one when the pin is bumped.
    private readonly MsSqlContainer _sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04").Build();

    private ServiceProvider? _services;

    internal SaveConflictLogs Logs { get; } = new();

    public ServiceProvider Services => _services ?? throw new InvalidOperationException("The fixture has not started.");

    public string ConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        await _sqlServer.StartAsync();
        ConnectionString = new SqlConnectionStringBuilder(_sqlServer.GetConnectionString())
        {
            InitialCatalog = "MmcaSaveConflictTier",
        }.ConnectionString;

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:SQLServerConnectionString"] = ConnectionString,
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(Logs));
        services.AddProblemDetails();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IEntityConfigurationAssemblyProvider, FixedAssemblyProvider>();
        services.AddSingleton<IDomainEventDispatcher, NoOpDomainEventDispatcher>();
        services.AddInfrastructure(configuration);
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using var scope = _services.CreateAsyncScope();
        await Context(scope.ServiceProvider).Database.EnsureCreatedAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        Logs.Dispose();
        await _sqlServer.DisposeAsync();
    }

    /// <summary>The scope's own context, the one its unit of work saves.</summary>
    /// <param name="services">The scope.</param>
    /// <returns>The context.</returns>
    internal static ApplicationDbContext Context(IServiceProvider services) =>
        services.GetRequiredService<IDbContextFactory>().GetDbContext(
            services.GetRequiredService<IDataSourceResolver>().ResolveLogical(DataSource.SQLServer, DataSourceKey.DefaultName));
}

/// <summary>A person whose address is unique and private.</summary>
[IdValueGenerated]
public sealed class ConflictMember : AuditableAggregateRootEntity<int>
{
    /// <summary>The unique index on the address.</summary>
    public const string EmailIndex = "UX_ConflictMember_Email";

    public string Email { get; set; } = string.Empty;

    public string? Label { get; set; }
}

/// <summary>Maps <see cref="ConflictMember"/> on SQL Server.</summary>
[UseDatabase("Default")]
internal sealed class ConflictMemberConfiguration : EntityTypeConfigurationSQLServer<ConflictMember, int>
{
    public override void Configure(EntityTypeBuilder<ConflictMember> builder)
    {
        base.Configure(builder);

        builder.Property(member => member.Email).IsRequired().HasMaxLength(200);
        builder.Property(member => member.Label).HasMaxLength(200);
        builder.HasIndex(member => member.Email).IsUnique().HasDatabaseName(ConflictMember.EmailIndex);
    }
}

/// <summary>Keeps every line as the texts a provider could write from it.</summary>
internal sealed class SaveConflictLogs : ILoggerProvider
{
    private readonly ConcurrentQueue<Line> _lines = new();

    public IReadOnlyList<Line> Lines => [.. _lines];

    public ILogger CreateLogger(string categoryName) => new LineLogger(this, categoryName);

    public void Dispose()
    {
        // Nothing to release: the lines live as long as the fixture.
    }

    /// <summary>One line: its message, its structured values and its exception chain in one text.</summary>
    /// <param name="Category">The logger's category.</param>
    /// <param name="Level">The level.</param>
    /// <param name="Text">Everything the line holds.</param>
    internal sealed record Line(string Category, LogLevel Level, string Text);

    private sealed class LineLogger(SaveConflictLogs logs, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            List<string?> texts = [formatter(state, exception)];
            foreach (var (_, value) in state as IEnumerable<KeyValuePair<string, object?>> ?? [])
            {
                texts.Add(Convert.ToString(value, CultureInfo.InvariantCulture));
            }

            for (var current = exception; current is not null; current = current.InnerException)
            {
                texts.Add(current.ToString());
                texts.Add(current.Message);
            }

            logs._lines.Enqueue(new Line(categoryName, logLevel, string.Join(Environment.NewLine, texts)));
        }
    }
}
