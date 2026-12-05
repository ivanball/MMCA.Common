using System.Diagnostics.CodeAnalysis;
using Google.Cloud.Firestore;
using Google.Cloud.Storage.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.Interfaces.Infrastructure.Storage;
using MMCA.Common.Aspire.Integrations;
using MMCA.Common.Gcp.CloudSql;
using MMCA.Common.Gcp.Notifications;
using MMCA.Common.Gcp.Storage;
using MMCA.Common.Infrastructure;

namespace MMCA.Common.Gcp;

/// <summary>
/// Service registrations for the Google Cloud implementations of the framework's cloud-neutral
/// abstractions. Each call swaps one inert core default for its Google Cloud implementation, and each
/// is a no-op when its configuration is incomplete, so hosts register them unconditionally and
/// deployments switch the capability on by configuration alone.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with extension(T) blocks, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static class GcpServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers Google Cloud Storage as the <see cref="IFileStorageService"/> (ADR-045), replacing
        /// the unconfigured core default. Reads the <c>FileStorage</c> section, the one the Azure and
        /// S3 adapters read, through keys of its own: the required <c>GcsBucket</c>;
        /// <c>GcsPublicBaseUrl</c> (a CDN or load balancer domain the returned URLs are built on);
        /// <c>GcsServiceUrl</c> (an endpoint override such as the fake-gcs-server emulator, called
        /// without credentials when it is plain HTTP); and <c>GcsProjectId</c> (the quota project for
        /// user credentials). The client authenticates with Application Default Credentials; there
        /// are no HMAC keys. It is built when the host starts (<c>ValidateOnStart</c>), so a host with
        /// no usable credentials fails its boot rather than every upload. A section without a <c>GcsBucket</c> makes this a no-op, even when it
        /// carries the S3 <c>Bucket</c> or the Azure <c>ContainerName</c>, so hosts register it
        /// unconditionally. A <see cref="StorageClient"/> the host registered first is used as is
        /// (the same TryAdd posture as the Azure and S3 adapters), so it must point at the same
        /// endpoint. The identity needs <c>storage.objects.create</c> and <c>storage.objects.delete</c>
        /// on the bucket, the second also for overwriting an existing object
        /// (<c>roles/storage.objectUser</c> covers both).
        /// </summary>
        /// <param name="configuration">Application configuration providing the <c>FileStorage</c> section.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddGoogleCloudStorage(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            services.AddOptions<GcsFileStorageSettings>()
                .Bind(configuration.GetSection(GcsFileStorageSettings.SectionName));

            var settings = configuration.GetSection(GcsFileStorageSettings.SectionName).Get<GcsFileStorageSettings>();
            if (settings is null || string.IsNullOrWhiteSpace(settings.GcsBucket))
            {
                return services;
            }

            services.TryAddSingleton(_ => GcsStorageClientFactory.Create(settings));

            // Built at host start (ValidateOnStart), not on the first upload: a client that cannot be
            // built (no Application Default Credentials, an unusable endpoint) fails the boot instead of
            // surfacing on every request, as the native push tripwire does for its sender.
            services.AddOptions<GcsFileStorageSettings>()
                .Validate<StorageClient>(static (_, client) => client is not null, "The Cloud Storage client could not be built.")
                .ValidateOnStart();
            services.AddTransient<IFileStorageService, GcsFileStorageService>();

            return services;
        }

        /// <summary>
        /// Switches every PostgreSQL connection onto Cloud SQL IAM database authentication: the
        /// password becomes an OAuth2 access token from Application Default Credentials for the
        /// <c>https://www.googleapis.com/auth/sqlservice.login</c> scope, handed to Npgsql through the
        /// core data-source configurator (refreshed every minute, 30 seconds after a failure), so the
        /// contexts, the readiness check and the built-in PostgreSQL broker share one data source per
        /// connection string. Reads <c>CloudSql:IamAuthentication:Enabled</c>, the gate; absent or false
        /// makes this a no-op. The connection strings carry no password (a static one alongside the
        /// token makes Npgsql refuse the data source), name the IAM database user as <c>Username</c>
        /// (a service account's email without <c>.gserviceaccount.com</c>), and must require TLS
        /// (<c>SSL Mode=Require</c>, <c>VerifyCA</c> or <c>VerifyFull</c>), because the token is sent as
        /// the password. Behind the Cloud SQL Auth Proxy use its <c>--auto-iam-authn</c> flag instead.
        /// The identity needs <c>roles/cloudsql.instanceUser</c> and <c>roles/cloudsql.client</c>.
        /// SQL Server, SQLite and Cosmos sources are untouched: Cloud SQL for SQL Server has no IAM
        /// database authentication, so it keeps a password connection string (from Secret Manager
        /// through <c>AddGoogleSecretManagerConfiguration</c>) or, on SQL Server 2022 and later, uses
        /// Microsoft Entra ID through the SqlClient extension in MMCA.Common.Azure.
        /// </summary>
        /// <param name="configuration">Application configuration providing <c>CloudSql:IamAuthentication</c> and the connection strings.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// A configured PostgreSQL connection string does not require TLS (the message names its key).
        /// </exception>
        public IServiceCollection AddCloudSqlIamAuthentication(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var settings = configuration.GetSection(CloudSqlIamAuthenticationSettings.SectionPath).Get<CloudSqlIamAuthenticationSettings>();
            if (settings is not { Enabled: true })
            {
                return services;
            }

            // Deterministic: a connection string already in configuration that would send the token
            // in clear fails here, at registration, not on the first query.
            CloudSqlIamAuthenticationConfigurator.EnsureConfiguredConnectionStringsAreEncrypted(configuration);

            // The receipt the core startup tripwire checks, left only past the gate: the gate set
            // without this call fails the host instead of letting it log in with whatever password the
            // connection string carries.
            if (!services.Any(static descriptor =>
                    descriptor.ServiceType == typeof(HostIntegrationMarker)
                    && descriptor.ImplementationInstance is HostIntegrationMarker marker
                    && string.Equals(marker.Name, HostIntegrationNames.GoogleCloudSqlIamAuthentication, StringComparison.Ordinal)))
            {
                services.AddSingleton(new HostIntegrationMarker(HostIntegrationNames.GoogleCloudSqlIamAuthentication));
            }

            return services.AddNpgsqlDataSourceConfigurator(new CloudSqlIamAuthenticationConfigurator());
        }

        /// <summary>
        /// Registers OS-level native push delivery through Firebase Cloud Messaging (ADR-044),
        /// replacing the core <c>NullNativePushSender</c> / <c>NullPushDeviceRegistrar</c> pair. Sends go
        /// over the FCM HTTP v1 API (FirebaseAdmin) with Application Default Credentials. An FCM token
        /// carries no owner, so a Firestore collection is the installation registry: one document per
        /// installation id (fields <c>UserId</c>, <c>Platform</c>, <c>PushChannel</c>, <c>UpdatedAt</c>),
        /// and the ownership rules of <see cref="IPushDeviceRegistrar"/> (handover on a matching push
        /// channel, owner-scoped delete) are Firestore transactions on it. Only FCM registration tokens are accepted:
        /// FCM delivers to iOS when the iOS app registers its FCM token (the message carries the APNs
        /// block), and a raw APNs token fails validation with <c>PushDevice.UnsupportedPlatform</c>.
        /// <para>
        /// Reads the shared gate <c>NativePush:Enabled</c> and the <c>NativePush:Fcm</c> section:
        /// <c>ProjectId</c> (the Firebase project, which also holds the Firestore database)
        /// and <c>InstallationsCollection</c>. When the gate is off, or either is missing, the call is a no-op, so hosts register it unconditionally and deployments
        /// switch the channel on by configuration alone. Credentials come from Application Default
        /// Credentials (workload identity in production, <c>GOOGLE_APPLICATION_CREDENTIALS</c> or
        /// <c>gcloud auth application-default login</c> locally), so there is no key-file setting.
        /// </para>
        /// <para>
        /// The Firestore database (native mode, the project's default database) is provisioned outside
        /// the application; <c>UserId</c> equality is served by the automatic single-field index. The
        /// identity needs <c>roles/firebasecloudmessaging.admin</c> (sends) and
        /// <c>roles/datastore.user</c>. A <see cref="FirestoreDb"/> the host registered first is used as
        /// is, so it must point at the same project. FirebaseAdmin's app registry is process-global, so
        /// each registration creates its own uniquely named app on first use and deletes it with the
        /// service provider; a host that creates its own default app is unaffected.
        /// </para>
        /// </summary>
        /// <param name="configuration">Application configuration providing the <c>NativePush</c> section.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddFirebaseCloudMessagingPush(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var section = configuration.GetSection(FcmNativePushSettings.SectionPath);
            var settings = section.Get<FcmNativePushSettings>();
            if (!bool.TryParse(configuration[FcmNativePushSettings.EnabledKey], out var enabled)
                || !enabled
                || settings is not { IsComplete: true })
            {
                return services;
            }

            services.AddOptions<FcmNativePushSettings>().Bind(section);
            services.TryAddSingleton(_ => FcmPushClientFactory.CreateFirestore(settings));
            services.TryAddSingleton<IFcmMessagingClient>(_ => FcmPushClientFactory.CreateMessaging(settings));
            services.TryAddSingleton<IFcmInstallationRegistry, FirestoreInstallationRegistry>();
            services.AddTransient<INativePushSender, FcmNativePushSender>();
            services.AddTransient<IPushDeviceRegistrar, FcmPushDeviceRegistrar>();

            return services;
        }
    }
}
