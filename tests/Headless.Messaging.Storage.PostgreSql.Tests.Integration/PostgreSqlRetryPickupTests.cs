// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

/// <summary>
/// Ordinary and orphaned received rows are claimed by separate pickups over one retry index, so a backlog of one kind must
/// not be read by the pickup of the other.
/// </summary>
[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlRetryPickupTests(PostgreSqlTestFixture fixture) : TestBase
{
    private readonly string _schema = $"retry_pickup_{Guid.NewGuid():N}";

    protected override async ValueTask DisposeAsyncCore()
    {
        // The test's token may already be cancelled; the command is bounded by its own timeout.
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync($"""DROP SCHEMA IF EXISTS "{_schema}" CASCADE;""");
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_read_the_other_kinds_backlog(bool orphanBacklog)
    {
        // given: a long finished history, one due row of each kind, and 2,000 more of the kind the measured pickup leaves
        await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, _schema, AbortToken);
        var table = TestStorageOptions.TableNames(_schema).GetReceivedTableName();
        // One pooled connection, because a backend reports only its own pending row counts on demand.
        await using var dataSource = new NpgsqlDataSourceBuilder(
            new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = 1 }.ConnectionString
        ).Build();
        await using (var connection = await dataSource.OpenConnectionAsync(AbortToken))
        {
            await connection.ExecuteAsync(
                $$"""
                INSERT INTO {{table}} ("id","version","name","content","retries","added","status_name","message_id",
                    "intent_type","next_retry_at","is_inbox_record","is_inbox_orphaned","generation_incarnation_id",
                    "lifecycle_id","contract_identity","contract_version","consumer_identity")
                SELECT id,'v1','retry.plan','{"Headers":{},"Value":null}',0,statement_timestamp(),
                    CASE WHEN i<=2002 THEN 'Failed' ELSE 'Succeeded' END,i::text,@lane,
                    CASE WHEN i<=2 THEN statement_timestamp() - INTERVAL '1 minute'
                        WHEN i<=2002 THEN statement_timestamp() - INTERVAL '1 hour' END,
                    TRUE,CASE WHEN i<=2 THEN i=1 WHEN i<=2002 THEN @orphanBacklog ELSE FALSE END,
                    id,id,'retry.plan','v1','retry.plan'
                FROM (SELECT i,gen_random_uuid() id FROM generate_series(1,20000) i) seed;
                """,
                new { orphanBacklog, lane = (short)MessageLane.Bus }
            );
            await connection.ExecuteAsync($"ANALYZE {table};");
        }

        var storage = _Storage(dataSource);
        var before = await _RowsReadAsync(dataSource);

        // when
        var claimed = orphanBacklog
            ? await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, filter: null, AbortToken)
            : await storage.GetReceivedInboxOrphansOfNeedRetryAsync(
                MessageLane.Bus,
                consumerIdentities: null,
                AbortToken
            );

        // then: the pickup reads its own row, not the backlog in front of it
        claimed.Should().ContainSingle();
        (await _RowsReadAsync(dataSource) - before).Should().BeLessThan(50);
    }

    // The rows the server fetched from the received table, by scan or through an index.
    private async Task<long> _RowsReadAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync(AbortToken);
        await connection.ExecuteAsync("SELECT pg_stat_force_next_flush();");

        return await connection.ExecuteScalarAsync<long>(
            """
            SELECT seq_tup_read + COALESCE(idx_tup_fetch,0) FROM pg_stat_user_tables
            WHERE schemaname = @Schema AND relname = 'messaging_received';
            """,
            new { Schema = _schema }
        );
    }

    private RelationalDataStorage _Storage(NpgsqlDataSource dataSource)
    {
        var messagingOptions = Options.Create(new MessagingOptions { Version = "v1" });

        return new RelationalDataStorage(
            new PostgreSqlOptions { DataSource = dataSource }.ToStorage(),
            messagingOptions,
            TestStorageOptions.For(_schema),
            TestStorageOptions.TableNames(_schema),
            new JsonUtf8Serializer(messagingOptions),
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            TimeProvider.System,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );
    }
}
