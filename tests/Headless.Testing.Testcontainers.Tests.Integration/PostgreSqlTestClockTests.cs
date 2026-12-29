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

        await using var clocked = await _OpenAsync(clock.ConnectionString);
        (await _ReadsInstantAsync(clocked, start + TimeSpan.FromHours(1))).Should().BeTrue();
        await using var untouched = await _OpenAsync(PostgreSqlTestClock.WithSearchPath(other));
        await using var command = new NpgsqlCommand(
            "SELECT to_regnamespace('headless_test_clock') IS NULL AND now() = pg_catalog.now()",
            untouched
        );
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(true);
    }

    [Fact]
    public async Task should_let_the_reader_role_read_the_clock_but_not_move_it()
    {
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var database = await _CreateDatabaseAsync("clock_reader");
        // Upper case, a space, and a quote only survive a correctly quoted grant.
        var role = $"Clock \"Reader {Guid.NewGuid():N}";
        var quotedRole = $"\"{role.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        var password = Guid.NewGuid().ToString("N");
        var readerConnectionString = new NpgsqlConnectionStringBuilder(database)
        {
            Username = role,
            Password = password,
        }.ConnectionString;
        await _ExecuteAsync(database, $"CREATE ROLE {quotedRole} LOGIN PASSWORD '{password}'");

        try
        {
            var clock = await PostgreSqlTestClock.CreateAsync(database, new FakeTimeProvider(start), role, AbortToken);
            await using var reader = await _OpenAsync(PostgreSqlTestClock.WithSearchPath(readerConnectionString));

            (await _ReadsInstantAsync(reader, start)).Should().BeTrue();
            await clock.AdvanceAsync(TimeSpan.FromMinutes(5), AbortToken);
            (await _ReadsInstantAsync(reader, start + TimeSpan.FromMinutes(5))).Should().BeTrue();

            foreach (
                var write in new[]
                {
                    "SELECT setval('headless_test_clock.instant', 0)",
                    "SELECT nextval('headless_test_clock.instant')",
                }
            )
            {
                await using var command = new NpgsqlCommand(write, reader);
                var move = () => command.ExecuteScalarAsync(AbortToken);
                (await move.Should().ThrowAsync<PostgresException>())
                    .Which.SqlState.Should()
                    .Be(PostgresErrorCodes.InsufficientPrivilege);
            }

            (await _ReadsInstantAsync(reader, start + TimeSpan.FromMinutes(5))).Should().BeTrue();
        }
        finally
        {
            await using (var pooled = new NpgsqlConnection(PostgreSqlTestClock.WithSearchPath(readerConnectionString)))
            {
                NpgsqlConnection.ClearPool(pooled);
            }

            await _ExecuteAsync(database, $"DROP OWNED BY {quotedRole}; DROP ROLE {quotedRole}");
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
        await using var connection = await _OpenAsync(database);
        await using var command = new NpgsqlCommand(
            "SELECT to_regnamespace('headless_test_clock') IS NULL",
            connection
        );
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(true);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("reader\0")]
    [InlineData("public")]
    // 32 two-byte characters: 64 bytes, one past the limit.
    [InlineData("éééééééééééééééééééééééééééééééé")]
    public async Task should_reject_a_reader_role_that_cannot_name_one_role(string readerRole)
    {
        var install = () =>
            PostgreSqlTestClock.CreateAsync(fixture.ConnectionString, new FakeTimeProvider(), readerRole, AbortToken);

        await install.Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(readerRole));
    }

    [Theory]
    [InlineData(null, "headless_test_clock,pg_catalog,public")]
    [InlineData("app_schema,public", "headless_test_clock,pg_catalog,app_schema,public")]
    [InlineData("PG_CATALOG, app_schema ,\"headless_test_clock\"", "headless_test_clock,pg_catalog,app_schema")]
    [InlineData("\"a,pg_catalog\",\"PG_CATALOG\"", "headless_test_clock,pg_catalog,\"a,pg_catalog\",\"PG_CATALOG\"")]
    public void should_put_the_clock_ahead_of_the_callers_search_path(string? searchPath, string expected)
    {
        var connectionString = new NpgsqlConnectionStringBuilder { Host = "localhost", SearchPath = searchPath };

        var result = PostgreSqlTestClock.WithSearchPath(connectionString.ConnectionString);

        new NpgsqlConnectionStringBuilder(result).SearchPath.Should().Be(expected);
        PostgreSqlTestClock.WithSearchPath(result).Should().Be(result);
    }

    private async Task<string> _CreateDatabaseAsync(string suffix)
    {
        var database = fixture.DerivedDatabaseName(suffix);
        await fixture.CreateDatabaseAsync(database, AbortToken);

        return fixture.ConnectionStringFor(database);
    }

    private async Task<NpgsqlConnection> _OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private async Task _ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = await _OpenAsync(connectionString);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(AbortToken);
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
