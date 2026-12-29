// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

public sealed class PostgreSqlTestClockTests(HeadlessPostgreSqlFixture fixture)
    : TestBase,
        IClassFixture<HeadlessPostgreSqlFixture>
{
    [Fact]
    public async Task should_reject_a_clock_that_advances_on_every_read()
    {
        var fake = new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };
        var install = () => PostgreSqlTestClock.CreateAsync(fixture, fake, AbortToken);
        await install.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_move_only_opted_in_connections_including_open_transactions()
    {
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var fake = new FakeTimeProvider(start);
        var clock = await PostgreSqlTestClock.CreateAsync(fixture, fake, AbortToken);
        await using var connection = new NpgsqlConnection(clock.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var command = new NpgsqlCommand(
            "SELECT now() = @instant AND clock_timestamp() = @instant AND statement_timestamp() = @instant",
            connection,
            transaction
        );
        var parameter = command.Parameters.AddWithValue("instant", start);
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(true);

        var delta = TimeSpan.FromMicroseconds(1234567);
        await clock.AdvanceAsync(delta, AbortToken);
        fake.GetUtcNow().Should().Be(start + delta);
        parameter.Value = start + delta;
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(true);

        await using var normal = new NpgsqlConnection(fixture.ConnectionString);
        await normal.OpenAsync(AbortToken);
        await using var real = new NpgsqlCommand(
            "SELECT now() = pg_catalog.now() AND clock_timestamp() > @instant AND statement_timestamp() > @instant",
            normal
        );
        real.Parameters.AddWithValue("instant", start + delta);
        (await real.ExecuteScalarAsync(AbortToken)).Should().Be(true);

        var backwards = () => clock.AdvanceAsync(TimeSpan.FromSeconds(-1), AbortToken);
        await backwards.Should().ThrowAsync<ArgumentOutOfRangeException>();
        var cancelled = () => clock.AdvanceAsync(delta, new CancellationToken(canceled: true));
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        fake.GetUtcNow().Should().Be(start + delta);
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(true);
        await clock.AdvanceAsync(delta, AbortToken);
        fake.GetUtcNow().Should().Be(start + delta + delta);
    }

    [Fact]
    public async Task should_install_only_in_the_database_the_owner_connection_names()
    {
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var target = await _CreateDatabaseAsync("clock_target");
        var other = await _CreateDatabaseAsync("clock_other");

        var clock = await PostgreSqlTestClock.CreateAsync(
            target,
            new FakeTimeProvider(start),
            cancellationToken: AbortToken
        );
        await clock.AdvanceAsync(TimeSpan.FromHours(1), AbortToken);

        await using var clocked = await _OpenAsync(clock.ConnectionString, AbortToken);
        (await _ReadsInstantAsync(clocked, start + TimeSpan.FromHours(1))).Should().BeTrue();
        await using var untouched = await _OpenAsync(PostgreSqlTestClock.WithSearchPath(other), AbortToken);
        await using var command = new NpgsqlCommand(
            "SELECT to_regnamespace('headless_test_clock') IS NULL AND now() = pg_catalog.now()",
            untouched
        );
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(true);
    }

    [Fact]
    public async Task should_let_only_the_reader_role_read_the_clock_and_never_move_it()
    {
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var database = await _CreateDatabaseAsync("clock_reader");
        // Exactly 63 UTF-8 bytes. Upper case, a quote, a semicolon, and a parameter-like token only survive a
        // correctly quoted grant.
        var role = $"Clock \"Reader;@instant {Guid.NewGuid():N}éééé";
        var stranger = $"clock_stranger_{Guid.NewGuid():N}";
        var readerConnectionString = await _CreateRoleAsync(database, role);
        var strangerConnectionString = await _CreateRoleAsync(database, stranger);

        try
        {
            await _ExecuteAsync(
                database,
                $"CREATE SCHEMA app_schema; CREATE TABLE app_schema.marker (); "
                    + $"GRANT USAGE ON SCHEMA app_schema TO {_Quote(role)}; "
                    + $"GRANT SELECT ON app_schema.marker TO {_Quote(role)}",
                AbortToken
            );
            var clock = await PostgreSqlTestClock.CreateAsync(database, new FakeTimeProvider(start), role, AbortToken);
            var clocked = new NpgsqlConnectionStringBuilder(readerConnectionString) { SearchPath = "app_schema" };
            await using var reader = await _OpenAsync(
                PostgreSqlTestClock.WithSearchPath(clocked.ConnectionString),
                AbortToken
            );

            (await _ReadsInstantAsync(reader, start)).Should().BeTrue();
            await clock.AdvanceAsync(TimeSpan.FromMinutes(5), AbortToken);
            (await _ReadsInstantAsync(reader, start + TimeSpan.FromMinutes(5))).Should().BeTrue();
            await using var marker = new NpgsqlCommand("SELECT count(*) FROM marker", reader);
            (await marker.ExecuteScalarAsync(AbortToken)).Should().Be(0L);

            await _ShouldBeDeniedAsync(reader, "SELECT setval('headless_test_clock.instant', 0)");
            await _ShouldBeDeniedAsync(reader, "SELECT nextval('headless_test_clock.instant')");
            (await _ReadsInstantAsync(reader, start + TimeSpan.FromMinutes(5))).Should().BeTrue();

            await using var other = await _OpenAsync(strangerConnectionString, AbortToken);
            await _ShouldBeDeniedAsync(other, "SELECT headless_test_clock.now()");
        }
        finally
        {
            await _DropRoleAsync(database, role, readerConnectionString);
            await _DropRoleAsync(database, stranger, strangerConnectionString);
        }
    }

    [Fact]
    public async Task should_install_with_an_owner_that_is_not_a_superuser()
    {
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var database = await _CreateDatabaseAsync("clock_owner");
        var owner = $"clock_owner_{Guid.NewGuid():N}";
        var ownerConnectionString = await _CreateRoleAsync(database, owner);

        try
        {
            var name = new NpgsqlConnectionStringBuilder(database).Database!;
            await _ExecuteAsync(database, $"GRANT CREATE ON DATABASE {_Quote(name)} TO {owner}", AbortToken);

            var clock = await PostgreSqlTestClock.CreateAsync(
                ownerConnectionString,
                new FakeTimeProvider(start),
                cancellationToken: AbortToken
            );
            await clock.AdvanceAsync(TimeSpan.FromHours(1), AbortToken);

            await using var connection = await _OpenAsync(clock.ConnectionString, AbortToken);
            (await _ReadsInstantAsync(connection, start + TimeSpan.FromHours(1))).Should().BeTrue();
        }
        finally
        {
            await _DropRoleAsync(database, owner, ownerConnectionString);
        }
    }

    [Fact]
    public async Task should_install_nothing_when_the_reader_role_does_not_exist()
    {
        var database = await _CreateDatabaseAsync("clock_no_role");

        var install = () =>
            PostgreSqlTestClock.CreateAsync(
                database,
                new FakeTimeProvider(),
                $"missing_{Guid.NewGuid():N}",
                AbortToken
            );

        (await install.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.UndefinedObject);
        await using var connection = await _OpenAsync(database, AbortToken);
        await using var command = new NpgsqlCommand(
            "SELECT to_regnamespace('headless_test_clock') IS NULL",
            connection
        );
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(true);
    }

    private async Task<string> _CreateDatabaseAsync(string suffix)
    {
        var database = fixture.DerivedDatabaseName(suffix);
        await fixture.CreateDatabaseAsync(database, AbortToken);

        return fixture.ConnectionStringFor(database);
    }

    private async Task<string> _CreateRoleAsync(string database, string role)
    {
        var password = Guid.NewGuid().ToString("N");
        await _ExecuteAsync(database, $"CREATE ROLE {_Quote(role)} LOGIN PASSWORD '{password}'", AbortToken);

        return new NpgsqlConnectionStringBuilder(database) { Username = role, Password = password }.ConnectionString;
    }

    // Roles outlive the database on a shared server, so cleanup runs even when the test was cancelled.
    private static async Task _DropRoleAsync(string database, string role, string roleConnectionString)
    {
        foreach (var pooled in new[] { roleConnectionString, PostgreSqlTestClock.WithSearchPath(roleConnectionString) })
        {
            await using var connection = new NpgsqlConnection(pooled);
            NpgsqlConnection.ClearPool(connection);
        }

        await _ExecuteAsync(
            database,
            $"DROP OWNED BY {_Quote(role)}; DROP ROLE {_Quote(role)}",
            CancellationToken.None
        );
    }

    private static string _Quote(string identifier)
    {
        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private async Task _ShouldBeDeniedAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        var run = () => command.ExecuteScalarAsync(AbortToken);
        (await run.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    private static async Task<NpgsqlConnection> _OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);

        try
        {
            await connection.OpenAsync(cancellationToken);
        }
        catch
        {
            await connection.DisposeAsync();

            throw;
        }

        return connection;
    }

    private static async Task _ExecuteAsync(string connectionString, string sql, CancellationToken cancellationToken)
    {
        await using var connection = await _OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<bool> _ReadsInstantAsync(NpgsqlConnection connection, DateTimeOffset instant)
    {
        await using var command = new NpgsqlCommand(
            "SELECT now() = @instant AND clock_timestamp() = @instant AND statement_timestamp() = @instant",
            connection
        );
        command.Parameters.AddWithValue("instant", instant);

        return (bool)(await command.ExecuteScalarAsync(AbortToken))!;
    }
}
