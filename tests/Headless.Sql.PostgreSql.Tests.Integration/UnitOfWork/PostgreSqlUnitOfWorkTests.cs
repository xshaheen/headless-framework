// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
}
