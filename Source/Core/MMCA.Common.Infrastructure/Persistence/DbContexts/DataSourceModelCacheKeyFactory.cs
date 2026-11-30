using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts;

/// <summary>
/// Model cache key factory that keys EF's model cache by everything an <see cref="ApplicationDbContext"/>
/// model depends on beyond its type: the physical data source name, the model contributors that apply
/// to it (<see cref="ApplicationDbContext.ModelContributorKey"/>, ADR-148) and the declared strongly
/// typed identifiers (<see cref="ApplicationDbContext.StronglyTypedIdModelKey"/>). Required because one
/// context class per engine (e.g. <see cref="SQLServerDbContext"/>) is instantiated once per physical
/// database, each with a different EF model containing only that database's entities, and because an
/// optional table is mapped only where its contributor applies.
/// <para>
/// Without the source name, the first-built model would silently be reused for every physical source, so
/// queries would target tables that don't exist in the other databases. Without the contributors, a
/// process that builds two differently opted-in models (design-time model tests, for one, or two test
/// hosts) would get whichever was built first for both: contributor sets are fixed per HOST, not per
/// process, and EF's model cache is process-wide. EF builds the key after <c>OnConfiguring</c> has run on
/// the same instance (this factory is itself installed there), so the contributor list it reads is final.
/// </para>
/// </summary>
public sealed class DataSourceModelCacheKeyFactory : IModelCacheKeyFactory
{
    /// <inheritdoc />
    public object Create(DbContext context, bool designTime) =>
        context is ApplicationDbContext applicationDbContext
            ? (context.GetType(),
                applicationDbContext.DataSourceKey.Name,
                applicationDbContext.ModelContributorKey,
                applicationDbContext.StronglyTypedIdModelKey,
                designTime)
            : (context.GetType(), designTime);
}
