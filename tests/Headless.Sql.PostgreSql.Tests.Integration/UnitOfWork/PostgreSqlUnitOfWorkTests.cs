// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Tests;

/// <summary>
/// PostgreSQL-specific unit-of-work behavior beyond <see cref="UnitOfWorkResourceConformanceTests{TFixture}" />:
/// an aborted transaction must fail <c>CompleteAsync</c> with <c>25P02</c> instead of silently rolling back on commit.
/// </summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlUnitOfWorkTests(PostgreSqlUnitOfWorkFixture fixture) : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_a_failed_transaction_instead_of_completing_it(bool useEntityFramework)
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = PostgreSqlUnitOfWorkFixture.BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        var options = new DbContextOptionsBuilder().UseNpgsql(connection).Options;
        await using var db = new DbContext(options);
        await using var unit = useEntityFramework
            ? await factory.BeginAsync(db, AbortToken)
            : await factory.BeginAsync(connection, AbortToken);
        var completionCalls = 0;
        UnitOfWorkFailure? failure = null;
        unit.OnCompleted(() =>
        {
            completionCalls++;

            return ValueTask.CompletedTask;
        });
        unit.OnFailed(result =>
        {
            failure = result;

            return ValueTask.CompletedTask;
        });

        var transaction = (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unit.Resource!).Transaction;
        await PostgreSqlUnitOfWorkFixture.InsertProbeRowAsync(connection, transaction, "rolled back", AbortToken);
        await using var abort = new NpgsqlCommand("SELECT 1 / 0", connection, transaction);
        var failStatement = () => abort.ExecuteNonQueryAsync(AbortToken);
        (await failStatement.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.DivisionByZero);

        var complete = () => unit.CompleteAsync(AbortToken).AsTask();
        var reported = (await complete.Should().ThrowAsync<PostgresException>()).Which;

        reported.SqlState.Should().Be(PostgresErrorCodes.InFailedSqlTransaction);
        unit.State.Should().Be(UnitOfWorkState.Failed);
        failure.Should().Be(new UnitOfWorkFailure(UnitOfWorkFailureReason.Faulted, reported));
        completionCalls.Should().Be(0);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    /// <summary>
    /// The healthy path reads a status Npgsql keeps internal, and falls back to a query without it, so this fails when
    /// an Npgsql upgrade moves that status.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_commit_a_healthy_transaction_without_asking_the_server_about_it(bool useEntityFramework)
    {
        // given
        await fixture.ResetAsync(AbortToken);
        await using var provider = PostgreSqlUnitOfWorkFixture.BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        using var logs = new CapturingLoggerProvider();
        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
            builder.SetMinimumLevel(LogLevel.Debug).AddProvider(logs)
        );
        await using var dataSource = new NpgsqlDataSourceBuilder(fixture.ConnectionString)
            .UseLoggerFactory(loggerFactory)
            .Build();
        await using var connection = dataSource.CreateConnection();
        var options = new DbContextOptionsBuilder().UseNpgsql(connection).Options;
        await using var db = new DbContext(options);
        await using var unit = useEntityFramework
            ? await factory.BeginAsync(db, AbortToken)
            : await factory.BeginAsync(connection, AbortToken);
        var transaction = (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unit.Resource!).Transaction;
        await PostgreSqlUnitOfWorkFixture.InsertProbeRowAsync(connection, transaction, "committed", AbortToken);

        // when
        await unit.CompleteAsync(AbortToken);

        // then
        logs.Entries.Should().Contain(entry => entry.Message.Contains("INSERT", StringComparison.OrdinalIgnoreCase));
        logs.Entries.Should().NotContain(entry => entry.Message.Contains("SELECT 1", StringComparison.Ordinal));
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_not_corrupt_active_factory_transaction_when_stale_unit_holds_reused_npgsql_transaction()
    {
        // given — Npgsql reuses the same NpgsqlTransaction instance across consecutive transactions on a connection.
        await fixture.ResetAsync(AbortToken);
        await using var provider = PostgreSqlUnitOfWorkFixture.BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        var unit1 = await factory.BeginAsync(connection, AbortToken);
        var tx1 = (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unit1.Resource!).Transaction;
        await PostgreSqlUnitOfWorkFixture.InsertProbeRowAsync(connection, tx1, "unit1-rolled-back", AbortToken);
        await tx1.RollbackAsync(AbortToken);

        // Unbind stale unit1 (the shape a pooled context or late cleanup leaves) while the caller still holds unit1,
        // then start unit2 through IUnitOfWorkFactory on the same connection.
        DbConnectionUnitOfWorkBinding.Unbind(connection, unit1);

        await using var unit2 = await factory.BeginAsync(connection, AbortToken);
        var tx2 = (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unit2.Resource!).Transaction;
        ReferenceEquals(tx1, tx2).Should().BeTrue("Npgsql reuses its single NpgsqlTransaction instance per connection");
        await PostgreSqlUnitOfWorkFixture.InsertProbeRowAsync(connection, tx2, "unit2-committed", AbortToken);

        // when — stale unit1 attempts to complete, roll back, and dispose while unit2 is active on the reused tx.
        ((IRelationalUnitOfWorkResource)unit1.Resource!).IsTransactionCompleted.Should().BeTrue();
        var staleComplete = () => unit1.CompleteAsync(AbortToken).AsTask();
        await staleComplete.Should().ThrowAsync<InvalidOperationException>();
        await unit1.RollbackAsync();
        await unit1.DisposeAsync();

        // then — unit2's active transaction is untouched and commits durably.
        await unit2.CompleteAsync(AbortToken);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_not_corrupt_active_transaction_when_npgsql_recycles_transaction_across_distinct_pooled_connections()
    {
        // given — Npgsql pools one physical connector and its single NpgsqlTransaction instance across distinct
        // NpgsqlConnection checkouts from the same NpgsqlDataSource.
        await fixture.ResetAsync(AbortToken);
        await using var provider = PostgreSqlUnitOfWorkFixture.BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        var csb = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = 1 };
        await using var dataSource = NpgsqlDataSource.Create(csb.ConnectionString);

        NpgsqlConnection conn1Ref;
        IUnitOfWork unit1;
        NpgsqlTransaction tx1;
        await using (var conn1 = await dataSource.OpenConnectionAsync(AbortToken))
        {
            conn1Ref = conn1;
            unit1 = await factory.BeginAsync(conn1, AbortToken);
            tx1 = (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unit1.Resource!).Transaction;
            await PostgreSqlUnitOfWorkFixture.InsertProbeRowAsync(conn1, tx1, "conn1-rolled-back", AbortToken);

            // Simulate the transaction being disposed and conn1 returning its physical connector to the pool
            // while unit1 was leaked (never unbound and never disposed).
            await tx1.RollbackAsync(AbortToken);
            await tx1.DisposeAsync();
        }

        await using var conn2 = await dataSource.OpenConnectionAsync(AbortToken);
        await using var unit2 = await factory.BeginAsync(conn2, AbortToken);
        var tx2 = (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unit2.Resource!).Transaction;
        ReferenceEquals(tx1, tx2)
            .Should()
            .BeTrue("Npgsql recycles the connector's NpgsqlTransaction across pooled connections");
        await PostgreSqlUnitOfWorkFixture.InsertProbeRowAsync(conn2, tx2, "conn2-committed", AbortToken);

        // when — earlier connection unbinds after conn2 already bound the recycled transaction, AND leaked unit1
        // tries to inspect, complete, roll back, and dispose while unit2 is active on conn2.
        DbConnectionUnitOfWorkBinding.Unbind(conn1Ref, unit1);
        ((IRelationalUnitOfWorkResource)unit1.Resource!).IsTransactionCompleted.Should().BeTrue();
        ((IRelationalUnitOfWorkResource)unit2.Resource!)
            .IsTransactionCompleted.Should()
            .BeFalse(
                "unbinding an earlier connection must not invalidate the active unit holding the recycled transaction"
            );
        var staleComplete = () => unit1.CompleteAsync(AbortToken).AsTask();
        await staleComplete
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer the active binding*");
        await unit1.RollbackAsync();
        await unit1.DisposeAsync();

        // then — unit2 on conn2 remains intact and commits durably.
        await unit2.CompleteAsync(AbortToken);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
    }
}
