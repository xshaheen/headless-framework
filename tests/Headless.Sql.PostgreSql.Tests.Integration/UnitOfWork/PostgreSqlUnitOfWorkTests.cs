// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;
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
}
