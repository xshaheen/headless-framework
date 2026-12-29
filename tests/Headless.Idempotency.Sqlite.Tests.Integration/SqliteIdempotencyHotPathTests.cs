// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Text;
using Headless.Idempotency;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqliteIdempotencyFixture>]
public sealed class SqliteIdempotencyHotPathTests(SqliteIdempotencyFixture fixture) : TestBase
{
    private const string _Contract = "hot-path.v1";
    private static readonly TimeSpan _Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _Retention = TimeSpan.FromHours(1);
    private static readonly IdempotencyFingerprint _Fingerprint = IdempotencyFingerprint.Compute("hot-path-request");

    [Fact]
    public async Task should_admit_set_recovery_point_and_complete_each_in_a_single_command()
    {
        // given
        await using var host = await fixture.CreateHostAsync(cancellationToken: AbortToken);
        var store = host.Services.GetRequiredService<IIdempotencyRecordStore>();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var key = $"hot-complete-{Guid.NewGuid():N}";
        var recordKey = new IdempotencyRecordKey(string.Empty, key);

        await using var connection = new CountingSqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        IdempotencyRecordState state = null!;
        var admitCommands = 0;
        var recoveryCommands = 0;
        var completeCommands = 0;
        // An insert that took long gets its lease refreshed by a second command, and a busy machine is slow enough for it.
        ((RelationalIdempotencyRecordStore)store).MaxUnrefreshedInsertWait = TimeSpan.MaxValue;

        await factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                // when - first-time admit
                connection.Reset();
                state = await store.LockOrAdmitAsync(unit, recordKey, _Fingerprint, _Lease, _Retention, AbortToken);
                admitCommands = connection.CommandsCreated;

                // when - set recovery point
                connection.Reset();
                await store.SetRecoveryPointAsync(
                    unit,
                    recordKey,
                    state.Generation!.Value,
                    "step-1",
                    Encoding.UTF8.GetBytes("state"),
                    _Contract,
                    AbortToken
                );
                recoveryCommands = connection.CommandsCreated;

                // when - complete
                connection.Reset();
                await store.CompleteAsync(
                    unit,
                    recordKey,
                    state.Generation.Value,
                    Encoding.UTF8.GetBytes("done"),
                    _Contract,
                    _Retention,
                    AbortToken
                );
                completeCommands = connection.CommandsCreated;
            },
            AbortToken
        );

        // then
        state.Inserted.Should().BeTrue();
        state.Generation.Should().BePositive();
        state.LastGeneration.Should().Be(state.Generation);
        state.LeaseExpiresAt.Should().NotBeNull();
        state.IsLeaseLive.Should().BeTrue();
        admitCommands.Should().Be(1, "first-time admission inserts and grants the lease in one SQL command");
        recoveryCommands.Should().Be(1, "SetRecoveryPointAsync runs one fenced command");
        completeCommands.Should().Be(1, "CompleteAsync runs one fenced command");

        var replay = await host.Operations.AdmitAsync(key, _Fingerprint, cancellationToken: AbortToken);
        replay.Disposition.Should().Be(IdempotentDisposition.Replay);
        Encoding.UTF8.GetString(replay.Result!.Payload.Span).Should().Be("done");
    }

    [Fact]
    public async Task should_release_in_a_single_command()
    {
        // given
        await using var host = await fixture.CreateHostAsync(cancellationToken: AbortToken);
        var store = host.Services.GetRequiredService<IIdempotencyRecordStore>();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var key = $"hot-release-{Guid.NewGuid():N}";
        var admitted = await host.Operations.AdmitAsync(
            key,
            _Fingerprint,
            leaseDuration: _Lease,
            retention: _Retention,
            cancellationToken: AbortToken
        );
        var recordKey = new IdempotencyRecordKey(string.Empty, key);

        await using var connection = new CountingSqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        var status = default(IdempotentLeaseStatus);
        var commands = 0;
        // An insert that took long gets its lease refreshed by a second command, and a busy machine is slow enough for it.
        ((RelationalIdempotencyRecordStore)store).MaxUnrefreshedInsertWait = TimeSpan.MaxValue;

        await factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                connection.Reset();

                // when
                status = await store.ReleaseAsync(unit, recordKey, admitted.Generation!.Value, _Retention, AbortToken);
                commands = connection.CommandsCreated;
            },
            AbortToken
        );

        // then
        status.Should().Be(IdempotentLeaseStatus.Released);
        commands.Should().Be(1, "ReleaseAsync runs one fenced command");
    }

    [Fact]
    public async Task should_add_several_tags_in_a_single_insert_command()
    {
        // given
        await using var host = await fixture.CreateHostAsync(cancellationToken: AbortToken);
        var store = host.Services.GetRequiredService<IIdempotencyRecordStore>();
        var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
        var key = $"hot-tags-{Guid.NewGuid():N}";
        var admitted = await host.Operations.AdmitAsync(
            key,
            _Fingerprint,
            leaseDuration: _Lease,
            retention: _Retention,
            cancellationToken: AbortToken
        );

        await using var connection = new CountingSqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        var commands = 0;
        // An insert that took long gets its lease refreshed by a second command, and a busy machine is slow enough for it.
        ((RelationalIdempotencyRecordStore)store).MaxUnrefreshedInsertWait = TimeSpan.MaxValue;

        await factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                connection.Reset();

                // when
                await store.AddTagsAsync(
                    unit,
                    new IdempotencyRecordKey(string.Empty, key),
                    admitted.Generation!.Value,
                    ["order:1", "customer:2", "item:3"],
                    AbortToken
                );
                commands = connection.CommandsCreated;
            },
            AbortToken
        );

        // then
        commands.Should().Be(2, "one command locks and checks the record, and one inserts every tag");
    }

    [Fact]
    public async Task should_report_database_clock_observed_at_on_in_flight_admission()
    {
        // given — first attempt holds a 30s lease in SQLite
        await using var host = await fixture.CreateHostAsync(cancellationToken: AbortToken);
        var key = $"inflight-clock-{Guid.NewGuid():N}";
        var lease = TimeSpan.FromSeconds(30);

        var first = await host.Operations.AdmitAsync(
            key,
            _Fingerprint,
            leaseDuration: lease,
            retention: _Retention,
            cancellationToken: AbortToken
        );
        first.IsAdmitted.Should().BeTrue();

        // when — second attempt hits the live lease
        var second = await host.Operations.AdmitAsync(
            key,
            _Fingerprint,
            leaseDuration: lease,
            retention: _Retention,
            cancellationToken: AbortToken
        );

        // then — ObservedAt is populated from SQLite's clock so LeaseExpiresAt - ObservedAt reflects the live lease
        second.Disposition.Should().Be(IdempotentDisposition.InFlight);
        second.ObservedAt.Should().NotBeNull();
        second.LeaseExpiresAt.Should().NotBeNull();
        var remaining = second.LeaseExpiresAt!.Value - second.ObservedAt!.Value;
        remaining.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(lease);
    }

    private sealed class CountingSqliteConnection(string connectionString) : SqliteConnection(connectionString)
    {
        private int _commandsCreated;

        public int CommandsCreated => Volatile.Read(ref _commandsCreated);

        public void Reset() => Interlocked.Exchange(ref _commandsCreated, 0);

        protected override DbCommand CreateDbCommand()
        {
            Interlocked.Increment(ref _commandsCreated);

            return base.CreateDbCommand();
        }
    }
}
