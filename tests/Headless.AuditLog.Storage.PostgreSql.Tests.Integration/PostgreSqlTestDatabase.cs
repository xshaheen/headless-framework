// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Tests;

/// <summary>Raw statements and host helpers against a PostgreSQL test database.</summary>
internal static class PostgreSqlTestDatabase
{
    public static async Task ExecuteAsync(string connectionString, string sql, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static Task DropSchemaAsync(string connectionString, string schema, CancellationToken cancellationToken)
    {
        return ExecuteAsync(connectionString, $"""DROP SCHEMA IF EXISTS "{schema}" CASCADE;""", cancellationToken);
    }

    public static Task<T> ScalarAsync<T>(string connectionString, string sql, CancellationToken cancellationToken)
    {
        return ScalarAsync<T>(connectionString, sql, [], cancellationToken);
    }

    public static async Task<T> ScalarAsync<T>(
        string connectionString,
        string sql,
        (string Name, object Value)[] parameters,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Reads the server's clock, which the owner's purge check and the partitions a migration creates follow.</summary>
    public static async Task<DateTimeOffset> ServerNowAsync(
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        return new(await ScalarAsync<DateTime>(connectionString, "SELECT now();", cancellationToken));
    }

    public static async Task<List<string>> ListAsync(
        string connectionString,
        string sql,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var values = new List<string>();

        while (await reader.ReadAsync(cancellationToken))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    public static Task<long> CountRowsAsync(string connectionString, string schema, CancellationToken cancellationToken)
    {
        return ScalarAsync<long>(
            connectionString,
            $"""SELECT COUNT(*) FROM "{schema}"."audit_log_entries";""",
            cancellationToken
        );
    }

    public static Task<long> CountRowsAsync(
        string connectionString,
        string schema,
        string column,
        object value,
        CancellationToken cancellationToken
    )
    {
        return ScalarAsync<long>(
            connectionString,
            $"""SELECT COUNT(*) FROM "{schema}"."audit_log_entries" WHERE "{column}" = @value;""",
            [(nameof(value), value)],
            cancellationToken
        );
    }

    public static Task<List<string>> ActionsAsync(
        string connectionString,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        return ListAsync(
            connectionString,
            $"""SELECT "action" FROM "{schema}"."{table}" ORDER BY "created_at", "id";""",
            cancellationToken
        );
    }

    /// <summary>Returns the names of the partitions of <paramref name="table"/>, in name order.</summary>
    public static Task<List<string>> PartitionsAsync(
        string connectionString,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        return ListAsync(
            connectionString,
            $"""
            SELECT c.relname::text
            FROM pg_inherits AS i
            JOIN pg_class AS c ON c.oid = i.inhrelid
            WHERE i.inhparent = '"{schema}"."{table}"'::regclass
            ORDER BY c.relname;
            """,
            cancellationToken
        );
    }

    public static IHost CreateHost(
        string connectionString,
        string schema,
        Action<AuditLogStorageOptions>? configureStorage = null,
        Action<AuditLogOptions>? configureOptions = null,
        Action<HostApplicationBuilder>? configureBuilder = null,
        bool setupResources = true
    )
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddHeadlessAuditLog(setup =>
        {
            if (configureOptions is not null)
            {
                setup.ConfigureOptions(configureOptions);
            }

            setup.ConfigureStorage(options =>
            {
                options.Schema = schema;
                configureStorage?.Invoke(options);
            });
            setup.UsePostgreSql(connectionString);
        });

        configureBuilder?.Invoke(builder);

        if (setupResources)
        {
            builder.Services.AddDeployStepsOnStartup(o => o.Seed = false);
        }

        return builder.Build();
    }

    public static async Task<IHost> StartHostAsync(
        string connectionString,
        string schema,
        Action<AuditLogStorageOptions>? configureStorage = null,
        Action<AuditLogOptions>? configureOptions = null,
        Action<HostApplicationBuilder>? configureBuilder = null,
        bool dropSchema = true,
        CancellationToken cancellationToken = default
    )
    {
        if (dropSchema)
        {
            await DropSchemaAsync(connectionString, schema, cancellationToken);
        }

        var host = CreateHost(connectionString, schema, configureStorage, configureOptions, configureBuilder);

        try
        {
            await host.StartAsync(cancellationToken);
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    public static async Task SaveAsync(
        IHost host,
        DateTimeOffset createdAt,
        string action,
        CancellationToken cancellationToken
    )
    {
        await using var scope = host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuditLogStore>();

        await store.SaveAsync(
            [new AuditLogEntryData { Action = action, CreatedAt = createdAt }],
            savingContext: new object(),
            cancellationToken
        );
    }
}
