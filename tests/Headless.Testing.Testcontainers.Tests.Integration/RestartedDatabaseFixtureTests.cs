// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using DotNet.Testcontainers.Containers;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Tests;

/// <summary>
/// A private database fixture whose server a test stopped and started again. Docker publishes the restarted server on
/// another host port, so everything the fixture does afterwards must ask for the port again.
/// </summary>
public sealed class RestartedDatabaseFixtureTests : TestBase
{
    [Fact]
    public async Task should_create_databases_when_the_postgresql_server_restarted()
    {
        // given
        await using var fixture = new PrivatePostgreSqlFixture();
        await ((IAsyncLifetime)fixture).InitializeAsync();
        await _RestartAsync(fixture.Container, fixture.PortCheck);
        var database = fixture.DerivedDatabaseName("later");

        // when
        await fixture.CreateDatabaseAsync(database, AbortToken);

        // then
        await using var connection = new NpgsqlConnection(fixture.ConnectionStringFor(database));
        (await _CurrentDatabaseAsync(connection, "SELECT current_database();")).Should().Be(database);
    }

    [Fact]
    public async Task should_create_databases_when_the_sql_server_restarted()
    {
        // given
        await using var fixture = new PrivateSqlServerFixture();
        await ((IAsyncLifetime)fixture).InitializeAsync();
        await _RestartAsync(fixture.Container, fixture.PortCheck);
        var database = fixture.DerivedDatabaseName("later");

        // when
        await fixture.CreateDatabaseAsync(database, AbortToken);

        // then
        await using var connection = new SqlConnection(fixture.ConnectionStringFor(database));
        (await _CurrentDatabaseAsync(connection, "SELECT DB_NAME();")).Should().Be(database);
    }

    [Fact]
    public async Task should_dispose_when_the_postgresql_server_stopped()
    {
        // given
        var fixture = new PrivatePostgreSqlFixture();
        await ((IAsyncLifetime)fixture).InitializeAsync();
        await fixture.Container.StopAsync(AbortToken);

        // when
        var act = async () => await fixture.DisposeAsync();

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_dispose_when_the_sql_server_stopped()
    {
        // given
        var fixture = new PrivateSqlServerFixture();
        await ((IAsyncLifetime)fixture).InitializeAsync();
        await fixture.Container.StopAsync(AbortToken);

        // when
        var act = async () => await fixture.DisposeAsync();

        // then
        await act.Should().NotThrowAsync();
    }

    private async Task _RestartAsync(IContainer container, PublishedPortCheck portCheck)
    {
        await container.StopAsync(AbortToken);
        await portCheck.StartAsync(container, AbortToken);
    }

    private async Task<object?> _CurrentDatabaseAsync(DbConnection connection, string sql)
    {
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // False positive: both callers pass a constant.
        command.CommandText = sql;
#pragma warning restore CA2100
        return await command.ExecuteScalarAsync(AbortToken);
    }

    private sealed class PrivatePostgreSqlFixture : HeadlessPostgreSqlFixture
    {
        // The test restarts the server, which would cut every other run on a shared one.
        protected override bool ShareContainer => false;
    }

    private sealed class PrivateSqlServerFixture : HeadlessSqlServerFixture
    {
        // The test restarts the server, which would cut every other run on a shared one.
        protected override bool ShareContainer => false;
    }
}
