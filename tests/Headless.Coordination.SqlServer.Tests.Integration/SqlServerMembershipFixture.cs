// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing.Testcontainers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[UsedImplicitly]
[CollectionDefinition]
public sealed class SqlServerMembershipFixture
    : HeadlessSqlServerFixture,
        ICollectionFixture<SqlServerMembershipFixture>,
        ICoordinationOracleFixture
{
    public void ConfigureProvider(IServiceCollection services, HeadlessCoordinationSetupBuilder setup)
    {
        setup.UseSqlServer(options => options.ConnectionString = ConnectionString);
    }

    public async Task<DateTimeOffset> ReadStoreClockAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0)", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        return await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken);
    }

    public async Task ShiftAsync(string clusterName, string nodeId, TimeSpan delta, CancellationToken cancellationToken)
    {
        // The oracle moves time in whole seconds, well inside DATEADD's int range.
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE headless.CoordinationNodeGeneration SET UpdatedAt = DATEADD(second, @seconds, UpdatedAt)
            WHERE ClusterName = @cluster AND NodeId = @node;
            UPDATE headless.CoordinationDescriptor SET CreatedAt = DATEADD(second, @seconds, CreatedAt)
            WHERE ClusterName = @cluster AND NodeId = @node;
            UPDATE headless.CoordinationLiveness
            SET LastBeat = DATEADD(second, @seconds, LastBeat), LeftAt = DATEADD(second, @seconds, LeftAt)
            WHERE ClusterName = @cluster AND NodeId = @node;
            """,
            connection
        );
        command.Parameters.AddWithValue("cluster", clusterName);
        command.Parameters.AddWithValue("node", nodeId);
        command.Parameters.AddWithValue("seconds", checked((int)delta.TotalSeconds));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public void PruneOnEverySnapshot(IMembershipStore store)
    {
        ((RelationalMembershipStore)store).MinPruneInterval = TimeSpan.Zero;
    }

    public async Task<StoredMembership> ReadRowsAsync(string clusterName, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT NodeId, CurrentIncarnation FROM headless.CoordinationNodeGeneration WHERE ClusterName = @cluster;
            SELECT NodeId, Incarnation, CAST(CASE WHEN LeftAt IS NULL THEN 0 ELSE 1 END AS bit)
            FROM headless.CoordinationLiveness WHERE ClusterName = @cluster;
            SELECT NodeId, Incarnation FROM headless.CoordinationDescriptor WHERE ClusterName = @cluster;
            """,
            connection
        );
        command.Parameters.AddWithValue("cluster", clusterName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var generations = new List<(string, long)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            generations.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        await reader.NextResultAsync(cancellationToken);
        var liveness = new List<(string, long, bool)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            liveness.Add((reader.GetString(0), reader.GetInt64(1), reader.GetBoolean(2)));
        }

        await reader.NextResultAsync(cancellationToken);
        var descriptors = new List<(string, long)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            descriptors.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return new StoredMembership(generations, liveness, descriptors);
    }
}

/// <summary>The differential oracle, the longest test here, on a database of its own.</summary>
[CollectionDefinition]
public sealed class SqlServerMembershipOracleCollection : ICollectionFixture<SqlServerMembershipFixture>;
