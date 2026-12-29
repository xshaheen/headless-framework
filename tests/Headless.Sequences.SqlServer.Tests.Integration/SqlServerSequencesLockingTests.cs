// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Sequences;
using Headless.Sequences.SqlServer;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// SQL Server locking behavior the shared suite cannot express: first use of a key is serialized by a per-key
/// transaction-owned <c>sp_getapplock</c> rather than by catching a duplicate-key error or holding a key-range lock,
/// so it holds under <c>XACT_ABORT ON</c> without blocking unrelated keys in the same gap.
/// </summary>
[Collection<SqlServerSequencesFixture>]
public sealed class SqlServerSequencesLockingTests(SqlServerSequencesFixture fixture) : TestBase
{
    [Fact]
    public async Task should_number_one_to_twenty_when_gap_free_units_race_on_a_new_key_under_xact_abort()
    {
        // Gap-free calls never retry, so a duplicate-key error (2627/2601) or a deadlock (1205) on first use would
        // fail a unit here, where the fast path's deadlock retry could hide it. XACT_ABORT ON makes any such error
        // doom the unit's transaction rather than just the statement.
        var name = $"race-{Guid.NewGuid():N}";
        await using var host = await _CreateGapFreeHostAsync(name);

        var values = await Task.WhenAll(
            Enumerable
                .Range(0, 20)
                .Select(_ =>
                    Task.Run(
                        async () =>
                        {
                            await using var connection = await _OpenWithXactAbortAsync();
                            long value = 0;
                            await host.Factory.RunAsync(
                                connection,
                                async (unit, _) =>
                                {
                                    value = await unit.Sequences.NextAsync(name, cancellationToken: AbortToken);
                                },
                                AbortToken
                            );

                            return value;
                        },
                        AbortToken
                    )
                )
        );

        values.Should().BeEquivalentTo(Enumerable.Range(1, 20).Select(static x => (long)x));
        (await fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(20);
    }

    [Fact]
    public async Task should_commit_a_gap_free_number_taken_on_a_new_key_under_xact_abort()
    {
        var name = $"xact-{Guid.NewGuid():N}";
        await using var host = await _CreateGapFreeHostAsync(name);
        await using var connection = await _OpenWithXactAbortAsync();
        IUnitOfWork observed = null!;
        await host.Factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                observed = unit;
                (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1);
                (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(2);
            },
            AbortToken
        );

        observed.State.Should().Be(UnitOfWorkState.Completed);
        (await fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(2);
    }

    [Fact]
    public async Task should_not_block_first_use_of_an_unrelated_new_key_while_a_gap_free_unit_is_open()
    {
        // Both keys belong to a tenant no other row uses, so no existing key sorts between them: without HOLDLOCK
        // key-range locks, creating a distinct key in the same B-tree gap proceeds without waiting on the open unit.
        var tenant = $"gap-{Guid.NewGuid():N}";
        const string gapFreeName = "a";
        const string fastName = "b";
        await using var host = await _CreateGapFreeHostAsync(gapFreeName);

        using (host.CurrentTenant.Change(tenant))
        {
            await fixture.RunUnitAsync(
                host,
                async unit =>
                {
                    (await unit.Sequences.NextAsync(gapFreeName, cancellationToken: AbortToken)).Should().Be(1);

                    var other = await Task.Run(
                            async () => await host.Generator.NextAsync(fastName, cancellationToken: AbortToken),
                            AbortToken
                        )
                        .WaitAsync(SequencesFixtureExtensions.ReleaseTimeout, AbortToken);

                    other.Should().Be(1);
                },
                AbortToken
            );
        }

        (await fixture.ReadValueAsync(new SequenceKey(tenant, gapFreeName, ""), AbortToken)).Should().Be(1);
        (await fixture.ReadValueAsync(new SequenceKey(tenant, fastName, ""), AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_hold_first_use_of_the_same_new_key_until_a_gap_free_unit_commits()
    {
        var tenant = $"same-{Guid.NewGuid():N}";
        const string name = "a";
        await using var host = await _CreateGapFreeHostAsync(name);

        using (host.CurrentTenant.Change(tenant))
        {
            Task<long> pending = null!;
            await fixture.RunUnitAsync(
                host,
                async unit =>
                {
                    (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1);

                    pending = Task.Run(
                        async () =>
                        {
                            long next = 0;
                            await fixture.RunUnitAsync(
                                host,
                                async other =>
                                {
                                    next = await other.Sequences.NextAsync(name, cancellationToken: AbortToken);
                                },
                                AbortToken
                            );

                            return next;
                        },
                        AbortToken
                    );
                    var first = await Task.WhenAny(
                        pending,
                        // real-wait: a call blocked on a database lock raises no signal; staying pending is the check
                        Task.Delay(SequencesFixtureExtensions.BlockedObservationWindow, AbortToken)
                    );

                    first
                        .Should()
                        .NotBeSameAs(pending, "concurrent first use of the same key waits for the lock holder");
                },
                AbortToken
            );

            (await pending.WaitAsync(SequencesFixtureExtensions.ReleaseTimeout, AbortToken)).Should().Be(2);
        }

        (await fixture.ReadValueAsync(new SequenceKey(tenant, name, ""), AbortToken)).Should().Be(2);
    }

    [Fact]
    public async Task should_not_hold_a_key_range_lock_when_a_stale_reported_advance_misses_an_absent_key()
    {
        var tenant = $"gap-{Guid.NewGuid():N}";
        const string reportedName = "a";
        const string fastName = "b";
        await using var host = await fixture.CreateHostAsync(
            setup =>
                setup.Policy(
                    reportedName,
                    new SequencePolicy
                    {
                        Mode = SequenceMode.Reported,
                        Start = 100,
                        Step = 5,
                    }
                ),
            AbortToken
        );

        using (host.CurrentTenant.Change(tenant))
        {
            await using var unit = await fixture.BeginUnitAsync(host, AbortToken);

            (await unit.Unit.Sequences.AdvanceToAsync(reportedName, 95, cancellationToken: AbortToken))
                .Should()
                .Be(new SequenceAdvance(SequenceAdvanceStatus.Stale, Previous: null));

            var spid = ((SqlConnection)unit.Connection).ServerProcessId;
            var rangeLocks = await fixture.ScalarAsync(
                """
                SELECT COUNT(*)
                FROM sys.dm_tran_locks
                WHERE request_session_id = @spid
                  AND resource_type = N'KEY'
                  AND request_mode LIKE N'Range%';
                """,
                AbortToken,
                ("spid", spid)
            );

            rangeLocks.Should().Be(0, "a stale read on an absent key must not hold a key-range lock");

            // While the unit is still open, a neighboring key in the same gap must proceed without waiting.
            (await host.Generator.NextAsync(fastName, cancellationToken: AbortToken)).Should().Be(1);

            await unit.CommitAsync(AbortToken);
        }

        (await fixture.ReadValueAsync(new SequenceKey(tenant, reportedName, ""), AbortToken)).Should().BeNull();
        (await fixture.ReadValueAsync(new SequenceKey(tenant, fastName, ""), AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_still_lock_an_existing_row_on_a_stale_reported_advance_below_baseline()
    {
        var tenant = $"lock-{Guid.NewGuid():N}";
        const string reportedName = "pos";
        await using var host = await fixture.CreateHostAsync(
            setup =>
                setup.Policy(
                    reportedName,
                    new SequencePolicy
                    {
                        Mode = SequenceMode.Reported,
                        Start = 100,
                        Step = 5,
                    }
                ),
            AbortToken
        );

        using (host.CurrentTenant.Change(tenant))
        {
            await fixture.RunUnitAsync(
                host,
                async unit =>
                {
                    await unit.Sequences.AdvanceToAsync(reportedName, 100, cancellationToken: AbortToken);
                },
                AbortToken
            );

            await using var unit = await fixture.BeginUnitAsync(host, AbortToken);

            (await unit.Unit.Sequences.AdvanceToAsync(reportedName, 95, cancellationToken: AbortToken))
                .Should()
                .Be(new SequenceAdvance(SequenceAdvanceStatus.Stale, Previous: 100));

            var spid = ((SqlConnection)unit.Connection).ServerProcessId;
            var updateLocks = await fixture.ScalarAsync(
                """
                SELECT COUNT(*)
                FROM sys.dm_tran_locks
                WHERE request_session_id = @spid
                  AND resource_type = N'KEY'
                  AND request_mode = N'U';
                """,
                AbortToken,
                ("spid", spid)
            );

            updateLocks.Should().BePositive("an existing row must remain locked until the unit commits");

            await unit.CommitAsync(AbortToken);
        }
    }

    [Fact]
    public async Task should_throw_operation_canceled_when_a_call_is_cancelled_while_its_increment_waits_on_the_server()
    {
        // SqlClient reports a cancel that interrupts a running command as a SqlException, not as the
        // OperationCanceledException every other engine throws. Holding the counter's row lock keeps the increment
        // running on the server, so the cancel always lands mid-command.
        var name = $"cancel-{Guid.NewGuid():N}";
        await using var host = await fixture.CreateHostAsync(cancellationToken: AbortToken);
        (await host.Generator.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1);

        await using var holder = new SqlConnection(fixture.CountersConnectionString);
        await holder.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(AbortToken);
        await using var lockRow = new SqlCommand(
            $"""
            SELECT [Value] FROM [{HeadlessStorageDefaults.Schema}].[{SqlServerSequencesOptions.DefaultTableName}]
                WITH (XLOCK, ROWLOCK)
            WHERE [TenantId] = N'' AND [Name] = @name AND [Partition] = N'';
            SELECT @@SPID;
            """,
            holder,
            transaction
        );
        lockRow.Parameters.AddWithValue("name", name);
        short holderSession;

        await using (var reader = await lockRow.ExecuteReaderAsync(AbortToken))
        {
            (await reader.ReadAsync(AbortToken)).Should().BeTrue();
            await reader.NextResultAsync(AbortToken);
            await reader.ReadAsync(AbortToken);
            holderSession = reader.GetInt16(0);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var call = host.Generator.NextAsync(name, cancellationToken: cts.Token).AsTask();

        // The server waits until the increment queues on the held lock, so the cancel below cannot reach the call
        // before its command does.
        await fixture.ScalarAsync(
            """
            WHILE NOT EXISTS (SELECT 1 FROM sys.dm_exec_requests WHERE blocking_session_id = @holder)
                WAITFOR DELAY '00:00:00.010';
            SELECT 1;
            """,
            AbortToken,
            ("holder", holderSession)
        );
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => call).Should().ThrowAsync<OperationCanceledException>();

        await transaction.RollbackAsync(AbortToken);
        (await host.Generator.NextAsync(name, cancellationToken: AbortToken)).Should().Be(2);
    }

    private ValueTask<SequencesHost> _CreateGapFreeHostAsync(string name)
    {
        return fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { Mode = SequenceMode.GapFree }),
            AbortToken
        );
    }

    private async Task<SqlConnection> _OpenWithXactAbortAsync()
    {
        var connection = new SqlConnection(fixture.CountersConnectionString);

        try
        {
            await connection.OpenAsync(AbortToken);
            await using var command = new SqlCommand("SET XACT_ABORT ON; SELECT @@OPTIONS & 16384;", connection);
            var xactAbort = Convert.ToInt32(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
            xactAbort.Should().NotBe(0, "the session must run with XACT_ABORT ON for the scenario to mean anything");

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();

            throw;
        }
    }
}
