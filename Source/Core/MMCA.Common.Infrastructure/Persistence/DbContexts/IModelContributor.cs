using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts;

/// <summary>
/// Adds an optional table (or any other model configuration) to the EF model of the relational
/// contexts it applies to (ADR-148). <see cref="ApplicationDbContext"/> resolves every registered
/// contributor in <c>OnConfiguring</c>, keeps the ones whose <see cref="AppliesTo"/> accepts the
/// context's physical source, and runs them from <c>OnModelCreating</c> in <see cref="Phase"/> order.
/// The framework's own optional tables (stored permission grants, feature-flag overrides, view-as
/// grants, passkeys, machine clients, webhook subscriptions, the job store, the change trail, refresh
/// sessions) are contributors registered by their feature's <c>AddX</c> call or by <c>AddInfrastructure</c>, so a new optional table
/// is a new contributor, never an edit to the base context.
/// </summary>
/// <remarks>
/// <para>
/// <b>Register it as a singleton</b>, idempotently, from the same call that turns the feature on:
/// <c>services.TryAddEnumerable(ServiceDescriptor.Singleton&lt;IModelContributor, MyContributor&gt;())</c>.
/// A contributor is resolved from the root provider (contexts are built by a singleton factory), so it
/// cannot take a scoped dependency. For <c>dotnet ef</c>, add the same contributor through
/// <c>DesignTimeDbContextOptions.AddModelContributor</c>, or the scaffolded migrations and the running
/// model disagree.
/// </para>
/// <para>
/// <b>The model cache keys on the contributor TYPES that apply</b> (in application order, beside the
/// context type and the source name), never on contributor state. So <see cref="Configure"/> must
/// depend only on the contributor's type and the engine it is handed: anything that should change the
/// model belongs in <see cref="AppliesTo"/> (which decides whether the type joins the key) or in a
/// distinct contributor type. A contributor whose <see cref="Configure"/> read a setting could hand a
/// second, differently configured host in the same process the first host's cached model. The rule is
/// EF's own <c>OnModelCreating</c> contract, restated for the extension point.
/// </para>
/// <para>
/// Relational engines only. Cosmos DB never runs the base model pipeline (its context maps its own
/// containers), so no contributor is consulted there.
/// </para>
/// </remarks>
public interface IModelContributor
{
    /// <summary>
    /// Gets where in <c>OnModelCreating</c> the contribution runs relative to the framework's
    /// soft-delete, tenant and concurrency passes. Contributors sharing a phase run in registration order.
    /// </summary>
    ModelContributorPhase Phase { get; }

    /// <summary>
    /// Whether this contribution belongs in the model of the context targeting <paramref name="source"/>:
    /// typically the feature is enabled AND <paramref name="source"/> is the database its settings
    /// name, so every other database's model (and its migrations) stays byte-identical. Called once per
    /// context instance, before the model is built or fetched from the cache.
    /// </summary>
    /// <param name="source">The physical data source (engine plus database name) the context targets.</param>
    /// <returns><see langword="true"/> to have <see cref="Configure"/> run for this context's model.</returns>
    bool AppliesTo(PhysicalDataSource source);

    /// <summary>
    /// Adds the contribution to the model being built. Runs at most once per cached model, so it must be
    /// a pure function of the contributor's type and <paramref name="engine"/> (see the remarks).
    /// </summary>
    /// <param name="modelBuilder">The model builder of the context being configured.</param>
    /// <param name="engine">
    /// The engine of the model being built, for the engine-shaped parts of a mapping (filtered-index
    /// identifier quoting, included columns).
    /// </param>
    void Configure(ModelBuilder modelBuilder, DataSource engine);
}
