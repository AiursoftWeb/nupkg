using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Aiursoft.DbTools;
using Aiursoft.DbTools.Sqlite;
using Aiursoft.Nupkg.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Aiursoft.Nupkg.Sqlite;

[ExcludeFromCodeCoverage]
public class SqliteSupportedDb(bool allowCache, bool splitQuery) : SupportedDatabaseType<NupkgDbContext>
{
    public override string DbType => "Sqlite";

    public override IServiceCollection RegisterFunction(IServiceCollection services, string connectionString)
    {
        return services.AddAiurSqliteWithCache<SqliteContext>(
            connectionString,
            allowCache: allowCache,
            splitQuery: splitQuery,
            onConnectionOpen: ApplyPragmas);
    }

    public override NupkgDbContext ContextResolver(IServiceProvider serviceProvider)
    {
        return serviceProvider.GetRequiredService<SqliteContext>();
    }

    // Runs on every EF connection open. Set busy_timeout first so the one-time WAL
    // transition and subsequent lock waits are bounded instead of failing immediately.
    // journal_mode is persistent on the database file; busy_timeout and synchronous are
    // per-connection settings and must be re-applied each time a connection opens.
    private static void ApplyPragmas(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "PRAGMA busy_timeout=5000;" +
            "PRAGMA journal_mode=WAL;" +
            "PRAGMA synchronous=NORMAL;";
        command.ExecuteNonQuery();
    }
}
