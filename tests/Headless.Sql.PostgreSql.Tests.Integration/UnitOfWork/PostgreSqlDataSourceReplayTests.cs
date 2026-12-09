// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// <c>RunAsync(NpgsqlDataSource, …)</c> against real server errors under the framework's default classification: a
/// serialization failure is what a <c>Serializable</c> workload is expected to replay, and a constraint violation
/// is a permanent fault that no replay can cure.
/// </summary>
[Collection<PostgreSqlUnitOfWorkFixture>]
public sealed class PostgreSqlDataSourceReplayTests(PostgreSqlUnitOfWorkFixture fixture) : TestBase
{
    private const string _RaiseSerializationFailure =
        "DO $$ BEGIN RAISE EXCEPTION 'simulated conflict' USING ERRCODE = 'serialization_failure'; END $$";

    private const string _RaiseUniqueViolation =
        "DO $$ BEGIN RAISE EXCEPTION 'simulated duplicate' USING ERRCODE = 'unique_violation'; END $$";

    [Fact]
    public async Task should_replay_a_serialization_failure_on_a_fresh_connection_with_the_default_classification()
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = _BuildProvider(configureReplay: true);
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        List<NpgsqlConnection> connections = [];

        var result = await factory.RunAsync(
            dataSource,
            async (unitOfWork, connection, ct) =>
            {
                connections.Add(connection);
                await fixture.InsertProbeRowAsync(unitOfWork, $"attempt-{connections.Count}", ct);

                if (connections.Count == 1)
                {
                    await _ExecuteAsync(unitOfWork, connection, _RaiseSerializationFailure, ct);
                }

                return connections.Count;
            },
            IsolationLevel.Serializable,
            cancellationToken: AbortToken
        );

        result.Should().Be(2, "SQLSTATE 40001 is transient under DefaultShouldHandle");
        connections[1].Should().NotBeSameAs(connections[0], "each attempt opens its own connection");
        connections.Should().OnlyContain(connection => connection.State == ConnectionState.Closed);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
    }

    [Theory]
    [InlineData(true, true, "23505")]
    [InlineData(false, false, "40001")]
    public async Task should_not_replay_permanent_faults_or_when_replay_is_disabled(
        bool configureReplay,
        bool raiseUniqueViolation,
        string expectedSqlState
    )
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = _BuildProvider(configureReplay);
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        var attempts = 0;

        var act = async () =>
            await factory.RunAsync(
                dataSource,
                async (unitOfWork, connection, ct) =>
                {
                    attempts++;
                    await _ExecuteAsync(
                        unitOfWork,
                        connection,
                        raiseUniqueViolation ? _RaiseUniqueViolation : _RaiseSerializationFailure,
                        ct
                    );
                },
                cancellationToken: AbortToken
            );

        var thrown = (await act.Should().ThrowAsync<PostgresException>()).Which;
        thrown.SqlState.Should().Be(expectedSqlState);
        attempts.Should().Be(1);
    }

    private static ServiceProvider _BuildProvider(bool configureReplay)
    {
        return RelationalUnitOfWorkFixtureSupport.BuildProvider(
            configure: configureReplay
                ? static services => RelationalUnitOfWorkFixtureSupport.ConfigureDefaultReplay(services)
                : null
        );
    }

    private static async Task _ExecuteAsync(
        IUnitOfWork unitOfWork,
        NpgsqlConnection connection,
        string sql,
        CancellationToken cancellationToken
    )
    {
        await using var command = new NpgsqlCommand(
            sql,
            connection,
            (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unitOfWork.Resource!).Transaction
        );
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
