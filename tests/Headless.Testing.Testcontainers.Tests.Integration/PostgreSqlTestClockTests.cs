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
}
