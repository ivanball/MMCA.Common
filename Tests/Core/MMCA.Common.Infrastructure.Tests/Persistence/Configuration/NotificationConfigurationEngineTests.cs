using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Domain.Notifications.UserNotifications;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration.Notifications;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Design;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Configuration;

/// <summary>
/// The notification configurations are declared for SQL Server, but a host that configures only
/// PostgreSQL substitutes its engine and applies them to the PostgreSQL model (M117). Their index
/// filters must then be PostgreSQL SQL (<c>"IsDeleted" = false</c>), not the bracketed SQL Server
/// literal, which is a syntax error on Npgsql. The SQL Server model keeps its bracketed form.
/// </summary>
/// <remarks>
/// Each case builds its context over its own source name: EF caches a built model per (context type,
/// source name) for the life of the process.
/// </remarks>
public sealed class NotificationConfigurationEngineTests
{
    private const string NotificationSource = "Notification";

    [Fact]
    public void OnAPostgreSqlOnlyHost_NotificationIndexFilters_UsePostgreSqlSyntax()
    {
        using var context = DesignTimeDbContextHelper.CreatePostgreSQL(
            ["--datasource", NotificationSource],
            options =>
            {
                options.ConnectionStrings = new ConnectionStringSettings
                {
                    PostgreSQLConnectionString = "Host=design;Database=main;Username=app",
                };
                options.DataSources[NotificationSource] = new DataSourceEntrySettings
                {
                    PostgreSQLConnectionString = "Host=design;Database=notification-engine;Username=app",
                };
                options.AddConfigurationAssembly(typeof(UserNotificationConfiguration).Assembly);
            });

        AssertUserNotificationIndexes(context, softDeleteFilter: "\"IsDeleted\" = false");
        DedupKeyIndex(context).GetFilter().Should().Be("\"DedupKey\" IS NOT NULL AND \"IsDeleted\" = false");
    }

    [Fact]
    public void OnASqlServerHost_NotificationIndexFilters_KeepTheBracketedForm()
    {
        using var context = DesignTimeDbContextHelper.CreateSqlServer(
            ["--datasource", NotificationSource],
            options =>
            {
                options.ConnectionStrings = new ConnectionStringSettings
                {
                    SQLServerConnectionString = "Server=design;Database=Main;",
                };
                options.DataSources[NotificationSource] = new DataSourceEntrySettings
                {
                    SQLServerConnectionString = "Server=design;Database=NotificationEngine;",
                };
                options.AddConfigurationAssembly(typeof(UserNotificationConfiguration).Assembly);
            });

        AssertUserNotificationIndexes(context, softDeleteFilter: "[IsDeleted] = 0");
        DedupKeyIndex(context).GetFilter().Should().Be("[DedupKey] IS NOT NULL AND [IsDeleted] = 0");
    }

    // The delivery retry guard counts soft-deleted rows too, so its index must carry no filter: a
    // filtered one could not answer the query, on either engine. Column order is part of the contract.
    private static void AssertUserNotificationIndexes(ApplicationDbContext context, string softDeleteFilter) =>
        context.Model.FindEntityType(typeof(UserNotification))!
            .GetIndexes()
            .Select(i => (Columns: string.Join(", ", i.Properties.Select(p => p.Name)), i.IsUnique, Filter: i.GetFilter()))
            .Should().BeEquivalentTo<(string Columns, bool IsUnique, string? Filter)>(
            [
                ("UserId, PushNotificationId", true, softDeleteFilter),
                ("UserId, IsRead", false, softDeleteFilter),
                ("PushNotificationId, UserId", false, null),
            ]);

    private static IIndex DedupKeyIndex(ApplicationDbContext context) =>
        context.Model.FindEntityType(typeof(PushNotification))!
            .GetIndexes()
            .Single(i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(PushNotification.DedupKey));
}
