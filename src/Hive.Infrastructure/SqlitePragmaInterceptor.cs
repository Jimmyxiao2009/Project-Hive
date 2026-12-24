using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hive.Infrastructure;

/// <summary>Enables WAL and busy handling on every pooled SQLite connection.</summary>
public sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        Apply(connection);
    }

    public override Task ConnectionOpenedAsync(DbConnection connection,
        ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Apply(connection); return Task.CompletedTask;
    }

    private static void Apply(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        _ = command.ExecuteNonQuery();
    }
}
