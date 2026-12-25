// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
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

    private const string _OutlastTimeout = "SELECT 1 FROM pg_sleep(30)";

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

    [Fact]
    public async Task should_not_replay_a_command_that_ran_past_its_timeout()
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = _BuildProvider(configureReplay: true);
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var dataSource = NpgsqlDataSource.Create(fixture.ConnectionString);
        var attempts = 0;

        var act = async () =>
            await factory.RunAsync(
                dataSource,
                async (unitOfWork, connection, ct) =>
                {
                    attempts++;
                    await fixture.InsertProbeRowAsync(unitOfWork, "timed-out", ct);
                    await _ExecuteAsync(unitOfWork, connection, _OutlastTimeout, ct, timeoutSeconds: 1);
                },
                cancellationToken: AbortToken
            );

        // A replay would hold the caller, and load the database, for the whole timeout again.
        (await act.Should().ThrowAsync<NpgsqlException>()).Which.InnerException.Should().BeOfType<TimeoutException>();
        attempts.Should().Be(1);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_not_replay_a_timed_out_command_under_the_retrying_ef_strategy()
    {
        await using var provider = RelationalUnitOfWorkFixtureSupport.BuildProvider(configure: services =>
            services
                .AddEntityFrameworkUnitOfWork()
                .AddDbContext<DbContext>(options =>
                    options.UseNpgsql(fixture.ConnectionString, static npgsql =>
                        npgsql.EnableRetryOnFailure(1, TimeSpan.Zero, errorCodesToAdd: null)
                    )
                )
        );
        await using var scope = provider.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await using var db = scope.ServiceProvider.GetRequiredService<DbContext>();
        db.Database.SetCommandTimeout(1);
        var attempts = 0;

        var act = async () =>
            await factory.RunAsync(
                db,
                async (_, ct) =>
                {
                    attempts++;
                    await db.Database.ExecuteSqlRawAsync(_OutlastTimeout, ct);
                },
                cancellationToken: AbortToken
            );

        (await act.Should().ThrowAsync<NpgsqlException>()).Which.InnerException.Should().BeOfType<TimeoutException>();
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
        CancellationToken cancellationToken,
        int timeoutSeconds = 30
    )
    {
        await using var command = new NpgsqlCommand(
            sql,
            connection,
            (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unitOfWork.Resource!).Transaction
        )
        {
            CommandTimeout = timeoutSeconds,
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
