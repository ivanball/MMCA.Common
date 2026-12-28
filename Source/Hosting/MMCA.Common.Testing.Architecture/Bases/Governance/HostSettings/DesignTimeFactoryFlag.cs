namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// One <c>Enable*</c> flag of a migrations project's design-time factory and the host setting it mirrors,
/// for <see cref="DesignTimeFactoryHostSettingsTestsBase"/>. The types are named by text, because this
/// package takes no framework reference.
/// </summary>
/// <param name="Name">The flag, as the factory sets it (for example <c>EnableScheduler</c>).</param>
/// <param name="Section">The settings section whose <c>Enabled</c> switches the feature on in the host.</param>
/// <param name="EntityType">The full name of the entity the flag adds to the model.</param>
/// <param name="InEveryDatabase">
/// Whether an enabled host has the table in each of its databases. Otherwise it has it in one, which
/// <c>{Section}:DataSourceName</c> names and which is <c>Default</c> when the setting is absent.
/// </param>
public sealed record DesignTimeFactoryFlag(string Name, string Section, string EntityType, bool InEveryDatabase = false)
{
    /// <summary><c>EnableAuditTrail</c> and <c>AuditTrail:Enabled</c>: the change history, in every database.</summary>
    public static DesignTimeFactoryFlag AuditTrail { get; } = new(
        "EnableAuditTrail", "AuditTrail", "MMCA.Common.Infrastructure.Persistence.AuditTrail.AuditTrailEntry", InEveryDatabase: true);

    /// <summary><c>EnableScheduler</c> and <c>Scheduler:Enabled</c>: the recurring jobs, in the default database.</summary>
    public static DesignTimeFactoryFlag Scheduler { get; } = new(
        "EnableScheduler", "Scheduler", "MMCA.Common.Infrastructure.Scheduling.ScheduledJobEntry");

    /// <summary>
    /// <c>EnableWebhooks</c> and <c>Webhooks:Enabled</c>: the webhook subscriptions. Not among the default
    /// flags, because an app may keep this table ahead of the switch so that turning it on needs no migration.
    /// </summary>
    public static DesignTimeFactoryFlag Webhooks { get; } = new(
        "EnableWebhooks", "Webhooks", "MMCA.Common.Domain.Webhooks.WebhookSubscription");
}
