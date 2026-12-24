// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqlServerMembershipFixture>]
public sealed class SqlServerMembershipNativeTests(SqlServerMembershipFixture fixture) : TestBase
{
    private const string _Schema = HeadlessStorageDefaults.Schema;

    [Fact]
    public async Task should_create_pascal_case_membership_schema_identifiers()
    {
        await using var node = await fixture.CreateNodeAsync(_Cluster(), "node-a", AbortToken);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // Both queries are scoped to the feature schema. Sibling tests configure their own schemas, so an
        // unscoped catalog read would pick up same-named tables from those and assert against the wrong ones.
        var tables = await _ReadStringsAsync(
            connection,
            $$"""
            SELECT t.name
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = N'{{_Schema}}'
              AND t.name LIKE 'Coordination%'
            ORDER BY t.name;
            """
        );
        var columns = await _ReadStringsAsync(
            connection,
            $$"""
            SELECT c.name
            FROM sys.columns c
            JOIN sys.tables t ON t.object_id = c.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = N'{{_Schema}}'
              AND t.name IN ('CoordinationDescriptor', 'CoordinationLiveness', 'CoordinationNodeGeneration')
            ORDER BY c.name;
            """
        );

        tables.Should().Contain("CoordinationDescriptor");
        tables.Should().Contain("CoordinationLiveness");
        tables.Should().Contain("CoordinationNodeGeneration");
        tables.Should().NotContain("coordination_descriptor");
        columns.Should().Contain("ClusterName");
        columns.Should().Contain("NodeId");
        columns.Should().Contain("CreatedAt");
        columns.Should().Contain("UpdatedAt");
        columns.Should().Contain("CurrentIncarnation");
        columns.Should().Contain("LastBeat");
        columns.Should().Contain("LeftAt");
        columns.Should().NotContain("cluster_name");
    }

    [Fact]
    public async Task should_succeed_when_multiple_hosts_initialize_concurrently_against_same_schema()
    {
        // Start from a freshly dropped schema so all five initializers race the same first-time DDL.
        await _DropSchemaAsync();

        var cluster = _Cluster();
        var nodeIds = Enumerable.Range(0, 5).Select(index => $"node-{index}").ToArray();

        // All initializers must complete without surfacing a duplicate-creation error from the concurrent DDL.
        var nodes = await Task.WhenAll(
            nodeIds.Select(nodeId => fixture.CreateNodeAsync(cluster, nodeId, AbortToken).AsTask())
        );

        try
        {
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(AbortToken);

            var generationCount = await _CountTablesAsync(connection, "CoordinationNodeGeneration");
            var descriptorCount = await _CountTablesAsync(connection, "CoordinationDescriptor");
            var livenessCount = await _CountTablesAsync(connection, "CoordinationLiveness");
            var livenessIndexCount = await _CountIndexesAsync(
                connection,
                "CoordinationLiveness",
                "IX_CoordinationLiveness_ClusterName_LastBeat"
            );

            // Each table and the liveness index must exist exactly once — a swallowed CREATE that actually failed
            // would leave a missing object, and a non-idempotent CREATE would have thrown above.
            generationCount.Should().Be(1);
            descriptorCount.Should().Be(1);
            livenessCount.Should().Be(1);
            livenessIndexCount.Should().Be(1);
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task should_reject_stale_and_impossible_heartbeats_without_mutating_current_generation()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);
        var store = second.Services.GetRequiredService<IMembershipStore>();
        var impossibleIdentity = new NodeIdentity(
            secondIdentity.NodeId,
            new NodeIncarnation(secondIdentity.Incarnation.Value + 1)
        );

        var staleAccepted = await store.HeartbeatAsync(
            new MembershipHeartbeatRequest { Identity = firstIdentity },
            AbortToken
        );
        var impossibleAccepted = await store.HeartbeatAsync(
            new MembershipHeartbeatRequest { Identity = impossibleIdentity },
            AbortToken
        );
        var currentAccepted = await store.HeartbeatAsync(
            new MembershipHeartbeatRequest { Identity = secondIdentity },
            AbortToken
        );
        var currentIncarnation = await _ReadCurrentIncarnationAsync(cluster);

        staleAccepted.Should().BeFalse();
        impossibleAccepted.Should().BeFalse();
        currentAccepted.Should().BeTrue();
        currentIncarnation.Should().Be(secondIdentity.Incarnation.Value);
    }

    [Fact]
    public async Task should_tolerate_concurrent_registration_and_heartbeat_stampede()
    {
        var cluster = _Cluster();
        var nodes = await Task.WhenAll(
            Enumerable
                .Range(0, 24)
                .Select(index => fixture.CreateLongLivedNodeAsync(cluster, $"node-{index % 4}", AbortToken).AsTask())
        );

        try
        {
            // Six processes per node id race registration. A process whose incarnation is superseded before its
            // descriptor write lands is refused (the duplicate-NodeId race); the last allocator for each node id always
            // registers, so every node id ends with its newest incarnation live.
            var outcomes = await Task.WhenAll(nodes.Select(node => _TryRegisterAsync(node.Membership)));
            var registered = nodes
                .Zip(outcomes)
                .Where(static pair => pair.Second is not null)
                .Select(static pair => (Node: pair.First, Identity: pair.Second!.Value))
                .ToArray();
            var currentPairs = registered
                .GroupBy(static pair => pair.Identity.NodeId)
                .Select(static group => group.MaxBy(static pair => pair.Identity.Incarnation.Value))
                .Select(static pair => (First: pair.Node, Second: pair.Identity))
                .ToArray();

            currentPairs.Should().HaveCount(4);
            var accepted = await Task.WhenAll(
                currentPairs.Select(pair => pair.First.Membership.HeartbeatAsync(AbortToken).AsTask())
            );
            var live = await nodes[0].Membership.GetLiveNodesAsync(AbortToken);

            accepted.Should().OnlyContain(x => x);
            live.Should().BeEquivalentTo(currentPairs.Select(static pair => pair.Second));
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    private static async Task<NodeIdentity?> _TryRegisterAsync(INodeMembership membership)
    {
        try
        {
            return await membership.RegisterAsync(AbortToken);
        }
        catch (MembershipRegistrationRejectedException)
        {
            return null;
        }
    }

    [Fact]
    public async Task should_classify_targeted_node_liveness_across_states()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        // Alive immediately after register (durable liveness established without a loop tick).
        (await store.ReadNodeLivenessAsync(identity, AbortToken)).Should().Be(NodeLivenessState.Alive);

        // Aged into the suspicion band -> Suspected.
        // real-wait: SQL Server SYSUTCDATETIME() ages the node's beat, so only real time moves it into the band
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.SuspectedWait, AbortToken);
        (await store.ReadNodeLivenessAsync(identity, AbortToken)).Should().Be(NodeLivenessState.Suspected);

        // Aged past the dead threshold but still inside the retention window -> Dead.
        // real-wait: SQL Server SYSUTCDATETIME() ages the node's beat, so only real time moves it into the band
        await TimeProvider.System.Delay(
            CoordinationFixtureExtensions.DeadButRetainedWait - CoordinationFixtureExtensions.SuspectedWait,
            AbortToken
        );
        (await store.ReadNodeLivenessAsync(identity, AbortToken)).Should().Be(NodeLivenessState.Dead);
    }

    [Fact]
    public async Task should_return_dead_for_targeted_read_after_graceful_leave()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        await store.LeaveAsync(identity, AbortToken);

        (await store.ReadNodeLivenessAsync(identity, AbortToken)).Should().Be(NodeLivenessState.Dead);
    }

    [Fact]
    public async Task should_return_null_for_targeted_read_of_stale_and_unregistered_identities()
    {
        var cluster = _Cluster();
        await using var first = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var firstIdentity = await first.Membership.RegisterAsync(AbortToken);

        await using var second = await fixture.CreateLongLivedNodeAsync(cluster, "node-a", AbortToken);
        var secondIdentity = await second.Membership.RegisterAsync(AbortToken);
        var store = second.Services.GetRequiredService<IMembershipStore>();
        var unregistered = new NodeIdentity(new NodeId("node-z"), new NodeIncarnation(1));

        (await store.ReadNodeLivenessAsync(firstIdentity, AbortToken)).Should().BeNull();
        (await store.ReadNodeLivenessAsync(unregistered, AbortToken)).Should().BeNull();
        (await store.ReadNodeLivenessAsync(secondIdentity, AbortToken)).Should().Be(NodeLivenessState.Alive);
    }

    [Fact]
    public async Task should_return_null_without_pruning_for_retention_expired_targeted_read()
    {
        var cluster = _Cluster();
        await using var node = await fixture.CreateShortRetentionNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        // Age past the retention window, then read the targeted path FIRST — before any snapshot read could
        // prune the row. The targeted path must produce absence by classification (null) without writing.
        // real-wait: SQL Server SYSUTCDATETIME() ages the node's beat, so only real time moves it into the band
        await TimeProvider.System.Delay(CoordinationFixtureExtensions.AfterShortPruneWait, AbortToken);

        var state = await store.ReadNodeLivenessAsync(identity, AbortToken);
        var livenessRows = await _CountClusterLivenessRowsAsync(cluster);

        state.Should().BeNull();
        // The retention-expired row must still be physically present: the targeted read classifies, never prunes.
        livenessRows.Should().Be(1);
    }

    [Fact]
    public async Task should_throw_operation_canceled_when_a_heartbeat_is_cancelled_while_it_waits_on_a_held_row()
    {
        // SqlClient reports a cancel that interrupts a running command as a SqlException, not as the
        // OperationCanceledException every other engine throws. Holding the node's liveness row keeps the heartbeat
        // running on the server, so the cancel always lands mid-command.
        var cluster = _Cluster();
        await using var node = await fixture.CreateNodeAsync(cluster, "node-a", AbortToken);
        var identity = await node.Membership.RegisterAsync(AbortToken);
        var store = node.Services.GetRequiredService<IMembershipStore>();

        await using var holder = new SqlConnection(fixture.ConnectionString);
        await holder.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(AbortToken);
        await using (
            var lockRow = new SqlCommand(
                $$"""
                SELECT 1 FROM {{_Schema}}.CoordinationLiveness WITH (XLOCK, ROWLOCK)
                WHERE ClusterName = @ClusterName AND NodeId = 'node-a';
                """,
                holder,
                transaction
            )
        )
        {
            lockRow.Parameters.AddWithValue("ClusterName", cluster);
            (await lockRow.ExecuteScalarAsync(AbortToken)).Should().NotBeNull();
        }

        short holderSession;
        await using (var spid = new SqlCommand("SELECT CAST(@@SPID AS smallint);", holder, transaction))
        {
            holderSession = (short)(await spid.ExecuteScalarAsync(AbortToken))!;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var request = new MembershipHeartbeatRequest { Identity = identity };
        var call = store.HeartbeatAsync(request, cts.Token).AsTask();

        // The server waits until the heartbeat queues on the held row, so the cancel cannot reach the call before its
        // command does.
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await using var wait = new SqlCommand(
                """
                WHILE NOT EXISTS (SELECT 1 FROM sys.dm_exec_requests WHERE blocking_session_id = @Holder)
                    WAITFOR DELAY '00:00:00.010';
                """,
                connection
            );
            wait.CommandTimeout = 0;
            wait.Parameters.AddWithValue("Holder", holderSession);
            await wait.ExecuteNonQueryAsync(AbortToken);
        }

        await cts.CancelAsync();

        // The driver throws OperationCanceledException itself when the cancel lands in a reader read, and SqlException when
        // it lands in the command; the call reports either as the cancellation.
        await FluentActions.Awaiting(() => call).Should().ThrowAsync<OperationCanceledException>();

        await transaction.RollbackAsync(AbortToken);
        (await store.HeartbeatAsync(request, AbortToken)).Should().BeTrue();
    }

    private static string _Cluster()
    {
        return "native-" + Guid.NewGuid().ToString("N");
    }

    private async Task<int> _CountClusterLivenessRowsAsync(string cluster)
    {
        const string sql = $"SELECT count(*) FROM {_Schema}.CoordinationLiveness WHERE ClusterName = @ClusterName;";

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("ClusterName", cluster);

        return Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }

    private async Task _DropSchemaAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(
            $$"""
            DROP TABLE IF EXISTS {{_Schema}}.CoordinationLiveness;
            DROP TABLE IF EXISTS {{_Schema}}.CoordinationDescriptor;
            DROP TABLE IF EXISTS {{_Schema}}.CoordinationNodeGeneration;
            DROP TABLE IF EXISTS {{_Schema}}.headless_schema_history;
            IF SCHEMA_ID(N'{{_Schema}}') IS NOT NULL EXEC(N'DROP SCHEMA [{{_Schema}}]');
            """,
            connection
        );

        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task<int> _CountTablesAsync(SqlConnection connection, string tableName)
    {
        const string sql = $$"""
            SELECT count(*)
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = N'{{_Schema}}'
              AND t.name = @TableName;
            """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("TableName", tableName);

        return Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }

    private async Task<int> _CountIndexesAsync(SqlConnection connection, string tableName, string indexName)
    {
        const string sql = $$"""
            SELECT count(*)
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = N'{{_Schema}}'
              AND t.name = @TableName
              AND i.name = @IndexName;
            """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("TableName", tableName);
        command.Parameters.AddWithValue("IndexName", indexName);

        return Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }

    private async Task<IReadOnlyList<string>> _ReadStringsAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        var values = new List<string>();

        while (await reader.ReadAsync(AbortToken))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private async Task<long> _ReadCurrentIncarnationAsync(string cluster)
    {
        const string sql = $$"""
            SELECT CurrentIncarnation
            FROM {{_Schema}}.CoordinationNodeGeneration
            WHERE ClusterName = @ClusterName
              AND NodeId = 'node-a';
            """;

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("ClusterName", cluster);

        return Convert.ToInt64(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }
}
