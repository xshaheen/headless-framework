// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>One test's SQLite job store file, deleted with the test.</summary>
internal sealed class SqliteJobsFile : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("headless-jobs-unit-");

    public string ConnectionString => $"Data Source={Path.Combine(_directory.FullName, "jobs.db")}";

    public static async Task ApplySchemaAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await new SchemaRunner(services.GetServices<SchemaContribution>()).ApplyAsync(cancellationToken);
    }

    /// <summary>Drops a job table, so a store operation that still reads it fails.</summary>
    public async Task DropTableAsync(
        IServiceProvider services,
        Func<JobsRelationalTables, JobsTable> table,
        CancellationToken cancellationToken
    )
    {
        var name = table(services.GetRequiredService<RelationalJobsStorage>().Tables).Sql;

        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP TABLE {name}";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }
}
