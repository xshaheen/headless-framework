// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Hosting;
using Headless.Testing.Testcontainers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class SqlServerAuditLogFixture : HeadlessSqlServerFixture, ICollectionFixture<SqlServerAuditLogFixture>;

/// <summary>Raw statements and host helpers against a SQL Server test database.</summary>
internal static class SqlServerTestDatabase
{
    public static async Task ExecuteAsync(string connectionString, string sql, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static Task DropSchemaAsync(string connectionString, string schema, CancellationToken cancellationToken)
    {
        return ExecuteAsync(
            connectionString,
            $"""
            IF OBJECT_ID(N'{schema}.AuditLogEntries', N'U') IS NOT NULL DROP TABLE [{schema}].[AuditLogEntries];
            IF OBJECT_ID(N'{schema}.headless_schema_history', N'U') IS NOT NULL DROP TABLE [{schema}].[headless_schema_history];
            IF EXISTS (SELECT * FROM sys.schemas WHERE name = N'{schema}') EXEC(N'DROP SCHEMA [{schema}]');
            """,
            cancellationToken
        );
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
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public static async Task<List<string>> ListAsync(
        string connectionString,
        string sql,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var values = new List<string>();

        while (await reader.ReadAsync(cancellationToken))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    public static Task<int> CountRowsAsync(string connectionString, string schema, CancellationToken cancellationToken)
    {
        return ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM [{schema}].[AuditLogEntries];",
            cancellationToken
        );
    }

    public static Task<int> CountRowsAsync(
        string connectionString,
        string schema,
        string column,
        object value,
        CancellationToken cancellationToken
    )
    {
        return ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM [{schema}].[AuditLogEntries] WHERE [{column}] = @value;",
            [("@value", value)],
            cancellationToken
        );
    }

    public static Task<List<string>> ActionsAsync(
        string connectionString,
        string schema,
        CancellationToken cancellationToken
    )
    {
        return ListAsync(
            connectionString,
            $"SELECT [Action] FROM [{schema}].[AuditLogEntries] ORDER BY [CreatedAt], [Id];",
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
            setup.UseSqlServer(connectionString);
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
