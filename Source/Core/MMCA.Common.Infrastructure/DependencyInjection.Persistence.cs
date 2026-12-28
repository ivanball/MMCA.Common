using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Infrastructure.Concurrency;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using Npgsql;

namespace MMCA.Common.Infrastructure;

public static partial class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers a configurator for the <see cref="NpgsqlDataSource"/> the PostgreSQL contexts and
        /// the PostgreSQL readiness check share, and switches PostgreSQL onto that shared data source:
        /// one per distinct connection string, built on first use and disposed with the container.
        /// Adapter packages call this from their own registration method (for example
        /// <c>AddAwsRdsIamAuthentication(configuration)</c>); a host calls it directly only for a
        /// configurator of its own. Order-independent relative to <c>AddInfrastructure</c> and
        /// <c>AddServiceDefaults</c>, since both sides look the data source up when it is first needed.
        /// Idempotent per configurator type.
        /// </summary>
        /// <param name="configurator">The configurator instance.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddNpgsqlDataSourceConfigurator(INpgsqlDataSourceConfigurator configurator)
        {
            ArgumentNullException.ThrowIfNull(configurator);

            services.TryAddEnumerable(ServiceDescriptor.Singleton<INpgsqlDataSourceConfigurator>(configurator));

            // The factory may return null for a key that is not a connection string; the container
            // passes that through as "not resolved" (GetKeyedService returns null).
            services.TryAddKeyedSingleton<NpgsqlDataSource>(
                KeyedService.AnyKey,
                (serviceProvider, key) => NpgsqlDataSources.Create(serviceProvider, key)!);

            return services;
        }
    }

    /// <summary>Registers what tells a save conflict from another failure, and what runs work again after one.</summary>
    /// <param name="services">The host's services.</param>
    private static void AddSaveConflictHandling(IServiceCollection services)
    {
        // Stateless classifier for a save rejected by a unique index, so a handler that lost an
        // insert race can answer with its own conflict instead of a raw 500. TryAdd, so a host
        // on another engine can register its own implementation first and keep it.
        services.TryAddSingleton<IUniqueConstraintViolationDetector, SqlServerUniqueConstraintViolationDetector>();

        // Sibling classifier for a save rejected by a moved concurrency token, so a handler that
        // claims work by writing a row can recognise losing that claim without catching an EF
        // exception type in the Application layer. TryAdd, like the one above.
        services.TryAddSingleton<IConcurrencyConflictDetector, EfCoreConcurrencyConflictDetector>();

        // Runs work again after a save conflict, for the handlers that ask for it. A singleton, so
        // the integration event handlers (singletons themselves) can take it.
        services.TryAddSingleton<IConflictRetry, ConflictRetry>();
    }
}
