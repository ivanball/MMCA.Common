using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;

/// <content>Chooses the database a transaction starts on before any context exists.</content>
public sealed partial class DbContextFactory
{
    /// <summary>
    /// The source a transaction starts on when no context exists yet: the default source when an entity
    /// maps to it, otherwise the first transaction-capable source an entity maps to (by engine, then
    /// name), so a host that maps nothing to the default database does not need one. With no such
    /// source at all it is the default.
    /// </summary>
    /// <remarks>
    /// The default goes through the resolver rather than being taken literally: in a host that configures
    /// no SQL Server connection this is the first thing an <c>ITransactional</c> command touches, and a
    /// literal SQL Server context would open a connection string that does not exist.
    /// </remarks>
    private DataSourceKey TransactionStartSource()
    {
        var defaultSource = _dataSourceResolver.ResolveLogical(DataSource.SQLServer, DataSourceKey.DefaultName);
        DataSourceKey[] candidates =
        [
            .. _entityDataSourceRegistry.GetPhysicalSourcesInUse()
                .Where(static key => DataSourceEngines.For(key.Engine).Capabilities.IsRelational)
                .OrderBy(static key => key.Engine)
                .ThenBy(static key => key.Name, StringComparer.Ordinal),
        ];

        return candidates.Length == 0 || candidates.Contains(defaultSource) ? defaultSource : candidates[0];
    }
}
