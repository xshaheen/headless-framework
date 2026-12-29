// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Headless.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tests.TestSetup;

namespace Tests;

[Collection<NpgsqlTestFixture>]
public sealed class NpgsqlConnectionFactoryTests(NpgsqlTestFixture fixture) : SqlConnectionFactoryTestBase
{
    public override string GetConnection()
    {
        return fixture.ConnectionString;
    }

    public override ISqlConnectionFactory GetFactory()
    {
        return new NpgsqlConnectionFactory(GetConnection());
    }

    [Fact]
    public async Task should_execute_sql_command()
    {
        // given
        await using var sut = GetCurrent();
        var connection = await sut.GetOpenConnectionAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE IF EXISTS test";
        await command.ExecuteNonQueryAsync(AbortToken);

        command.CommandText = "CREATE TABLE test (id INT PRIMARY KEY, Name TEXT)";
        await command.ExecuteNonQueryAsync(AbortToken);

        // when
        command.CommandText = "INSERT INTO test (Id, Name) VALUES (1, 'test')";
        await command.ExecuteNonQueryAsync(AbortToken);

        // then
        command.CommandText = "SELECT COUNT(*) FROM test";
        var result = await command.ExecuteScalarAsync(AbortToken);
        result.Should().Be(1);
    }

    [Fact]
    public async Task should_open_connections_from_password_stripped_datasource_without_owning_disposal()
    {
        var csb = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { PersistSecurityInfo = false };
        await using var dataSource = NpgsqlDataSource.Create(csb.ConnectionString);

        var services = new ServiceCollection();
        services.AddPostgreSqlSql(dataSource);

        await using (var provider = services.BuildServiceProvider())
        {
            var factory = provider.GetRequiredService<ISqlConnectionFactory>();
            await factory.PingAsync(AbortToken);

            await using var conn = await factory.CreateNewConnectionAsync(AbortToken);
            conn.State.Should().Be(System.Data.ConnectionState.Open);
        }

        // Disposing the service provider must not dispose the caller-owned NpgsqlDataSource.
        await using var afterDispose = await dataSource.OpenConnectionAsync(AbortToken);
        afterDispose.State.Should().Be(System.Data.ConnectionState.Open);
    }
}
