// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlInboxCollection>]
public sealed class PostgreSqlInboxStorageConformanceTests(PostgreSqlTestFixture fixture) : InboxStorageConformanceTests
{
    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.Options.MinimumInboxGuarantee = InboxGuarantee.Durable;
        setup.ConfigureStorage(storage => storage.Schema = $"inbox_conformance_{Guid.NewGuid():N}");
        setup.UsePostgreSql(fixture.ConnectionString);
    }

    protected override async Task<int?> CountCommandBatchesAsync(Func<Task> call)
    {
        var (commands, _) = await PostgreSqlCommandCounter.CountAsync(async () =>
        {
            await call();

            return true;
        });

        return commands.Count;
    }

    protected override async Task<bool> RefuseReceivedRowsOfAsync(IServiceProvider provider, string messageId)
    {
        var table = provider.GetRequiredService<IStorageTableNames>().GetReceivedTableName();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync($"ALTER TABLE {table} ADD CHECK (\"message_id\" <> '{messageId}');");

        return true;
    }

    protected override async Task<DateTimeOffset> GetStoreUtcNowAsync(IServiceProvider provider)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        var now = await connection.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()");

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
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        var aged = await connection.ExecuteAsync(
            $"""UPDATE {table} SET "added"=clock_timestamp()-@StoredFor,"next_retry_at"=clock_timestamp()-@DueFor WHERE "id"=@Id;""",
            new
            {
                Id = storageId,
                StoredFor = storedFor,
                DueFor = dueFor,
            }
        );
        aged.Should().Be(1);
    }
}
