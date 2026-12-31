// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Sql;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqlServerInboxCollection>]
public sealed class SqlServerInboxStorageConformanceTests(SqlServerTestFixture fixture) : InboxStorageConformanceTests
{
    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.Options.MinimumInboxGuarantee = InboxGuarantee.Durable;
        setup.ConfigureStorage(storage => storage.Schema = $"inbox_conformance_{Guid.NewGuid():N}");
        setup.UseSqlServer(fixture.ConnectionString);
    }

    protected override async Task<int?> CountCommandBatchesAsync(Func<Task> call)
    {
        // SqlClient also counts the trips that begin and commit a transaction, so the measure is what a transaction with
        // one trivial command costs.
        long oneCommandTransaction;
        using (var baseline = new SqlServerCommandCounter())
        {
            await SqlAutonomousTransaction.RunAsync(
                "test.baseline",
                () => new SqlConnection(fixture.ConnectionString),
                static (connection, transaction, cancellationToken) =>
                    connection.ExecuteScalarAsync<int>(
                        new CommandDefinition("SELECT 1", null, transaction, cancellationToken: cancellationToken)
                    ),
                TimeProvider.System,
                AbortToken
            );
            baseline.Commands.Should().Be(1);
            oneCommandTransaction = baseline.RoundTrips;
        }

        using var counter = new SqlServerCommandCounter();
        await call();
        counter.RoundTrips.Should().Be(oneCommandTransaction, "the group is one command in one transaction");

        return counter.Commands;
    }

    protected override async Task<bool> RefuseReceivedRowsOfAsync(IServiceProvider provider, string messageId)
    {
        var table = provider.GetRequiredService<IStorageTableNames>().GetReceivedTableName();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync($"ALTER TABLE {table} ADD CHECK ([MessageId] <> '{messageId}');");

        return true;
    }

    protected override async Task<DateTimeOffset> GetStoreUtcNowAsync(IServiceProvider provider)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        var now = await connection.ExecuteScalarAsync<DateTime>("SELECT SYSUTCDATETIME()");

        return new DateTimeOffset(now, TimeSpan.Zero);
    }

    protected override async Task AgeReceivedRowAsync(
        IServiceProvider provider,
        Guid storageId,
        TimeSpan storedFor,
        TimeSpan dueFor
    )
    {
        var table = provider.GetRequiredService<IStorageTableNames>().GetReceivedTableName();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        var aged = await connection.ExecuteAsync(
            $"""
            UPDATE {table}
            SET [Added]=TODATETIMEOFFSET(DATEADD(second,-@StoredForSeconds,SYSUTCDATETIME()),0),
                [NextRetryAt]=TODATETIMEOFFSET(DATEADD(second,-@DueForSeconds,SYSUTCDATETIME()),0)
            WHERE [Id]=@Id;
            """,
            new
            {
                Id = storageId,
                StoredForSeconds = (int)storedFor.TotalSeconds,
                DueForSeconds = (int)dueFor.TotalSeconds,
            }
        );
        aged.Should().Be(1);
    }
}
