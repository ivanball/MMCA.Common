namespace MMCA.Common.Infrastructure.Messaging.Transports;

/// <summary>
/// The <c>MessageBus:Provider</c> values the core packages handle themselves (<see cref="InProcess"/>,
/// <see cref="RabbitMq"/> and <see cref="PostgreSql"/>). Any other value names
/// an <see cref="IBrokerTransport"/> an adapter package registers: <c>AzureServiceBus</c> from
/// <c>MMCA.Common.Azure</c> or <c>AmazonSqs</c> from <c>MMCA.Common.Aws</c>. Values compare
/// case-insensitively.
/// </summary>
public static class MessageBusProviders
{
    /// <summary>
    /// In-process dispatch via <c>InProcessMessageBus</c>, the modular monolith deployment and the
    /// default when the setting is absent.
    /// </summary>
    public const string InProcess = "InProcess";

    /// <summary>RabbitMQ, the development microservice deployment and the test tier.</summary>
    public const string RabbitMq = "RabbitMq";

    /// <summary>
    /// The PostgreSQL transport: topic-to-queue subscriptions, queued messages (a delayed redelivery is
    /// a row hidden until its <c>visible_after</c>) and dead letters live in tables of a PostgreSQL
    /// database, so any managed PostgreSQL (Cloud SQL, Amazon RDS, Azure Database for
    /// PostgreSQL) or a self-hosted one is the broker. Built in and cloud-neutral: it needs a
    /// database, not a cloud service.
    /// </summary>
    public const string PostgreSql = "PostgreSql";

    /// <summary>
    /// The adapter-supplied transports the framework knows how to point a host at, keyed by provider
    /// name: the package to reference and the call to make before <c>AddBrokerMessaging</c>. Used only
    /// to make the registration error actionable; it registers nothing.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, (string Package, string Registration)> KnownAdapterTransports =
        new Dictionary<string, (string Package, string Registration)>(StringComparer.OrdinalIgnoreCase)
        {
            ["AzureServiceBus"] = ("MMCA.Common.Azure", "services.AddAzureServiceBusTransport()"),
            ["AmazonSqs"] = ("MMCA.Common.Aws", "services.AddAmazonSqsTransport()"),
        };

    /// <summary>Whether <paramref name="provider"/> selects in-process dispatch (blank counts as the default).</summary>
    /// <param name="provider">The configured provider name.</param>
    /// <returns><see langword="true"/> for <see cref="InProcess"/> or a blank value.</returns>
    internal static bool IsInProcess(string? provider) =>
        string.IsNullOrWhiteSpace(provider) || string.Equals(provider, InProcess, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="provider"/> selects the built-in RabbitMQ transport.</summary>
    /// <param name="provider">The configured provider name.</param>
    /// <returns><see langword="true"/> for <see cref="RabbitMq"/>.</returns>
    internal static bool IsRabbitMq(string? provider) =>
        string.Equals(provider, RabbitMq, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="provider"/> selects the built-in PostgreSQL transport.</summary>
    /// <param name="provider">The configured provider name.</param>
    /// <returns><see langword="true"/> for <see cref="PostgreSql"/>.</returns>
    internal static bool IsPostgreSql(string? provider) =>
        string.Equals(provider, PostgreSql, StringComparison.OrdinalIgnoreCase);
}
