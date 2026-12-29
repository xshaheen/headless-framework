// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.Sequences;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// The provider-neutral contract of tenant-scoped sequences, run against a real database. A provider leaf derives
/// from it, supplies its <see cref="ISequencesFixture" />, and overrides every test with <c>[Fact]</c>.
/// </summary>
/// <remarks>
/// Each test numbers its own freshly named counters, so tests never share a row and need no cleanup between them.
/// </remarks>
public abstract class SequencesConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : ISequencesFixture
{
    protected TFixture Fixture { get; } = fixture;

    #region Fast mode

    [Fact]
    public virtual async Task should_issue_exactly_one_to_hundred_when_two_hosts_call_concurrently()
    {
        var name = CreateName("receipt");
        const string tenant = "tenant-ae1";
        await using var hostA = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        long[] values;

        using (hostA.CurrentTenant.Change(tenant))
        {
            values = await Task.WhenAll(
                Enumerable
                    .Range(0, 100)
                    .Select(i =>
                        Task.Run(
                            async () =>
                                await (i % 2 == 0 ? hostA : hostB).Generator.NextAsync(
                                    name,
                                    cancellationToken: AbortToken
                                ),
                            AbortToken
                        )
                    )
            );
        }

        values.Should().BeEquivalentTo(Enumerable.Range(1, 100).Select(static x => (long)x));
        (await Fixture.ReadValueAsync(new SequenceKey(tenant, name, ""), AbortToken)).Should().Be(100);
    }

    [Fact]
    public virtual async Task should_never_issue_a_value_twice_when_two_hosts_take_values_from_blocks()
    {
        var name = CreateName("blocked");
        const int blockSize = 7;
        await using var hostA = await Fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { BlockSize = blockSize }),
            AbortToken
        );
        await using var hostB = await Fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { BlockSize = blockSize }),
            AbortToken
        );

        var values = await Task.WhenAll(
            Enumerable
                .Range(0, 100)
                .Select(i =>
                    Task.Run(
                        async () =>
                            await (i % 2 == 0 ? hostA : hostB).Generator.NextAsync(name, cancellationToken: AbortToken),
                        AbortToken
                    )
                )
        );

        // Each host holds its own block, so the values interleave and the last block of each host is partly unused,
        // but no value is ever issued twice and every one lies inside a block the counter reserved.
        var stored = await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken);
        values.Should().OnlyHaveUniqueItems().And.OnlyContain(v => v >= 1 && v <= stored);
        (stored % blockSize).Should().Be(0);
        stored.Should().BeLessThanOrEqualTo(100 + (2 * blockSize));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public virtual async Task should_never_issue_a_value_twice_when_a_callers_transaction_scope_rolls_back(
        int blockSize
    )
    {
        var name = CreateName("scoped");
        await using var hostA = await Fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { BlockSize = blockSize }),
            AbortToken
        );
        await using var hostB = await Fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { BlockSize = blockSize }),
            AbortToken
        );
        List<long> values = [];

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            values.Add(await hostA.Generator.NextAsync(name, cancellationToken: AbortToken));
        }

        // With blocks, host A still serves the block it reserved inside the scope, while host B asks the database.
        values.Add(await hostA.Generator.NextAsync(name, cancellationToken: AbortToken));
        values.Add(await hostB.Generator.NextAsync(name, cancellationToken: AbortToken));

        values.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public virtual async Task should_create_the_counter_once_when_first_calls_race_on_a_new_key()
    {
        var name = CreateName("first-use");
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var values = await Task.WhenAll(
            Enumerable
                .Range(0, 20)
                .Select(_ =>
                    Task.Run(
                        async () => await host.Generator.NextAsync(name, cancellationToken: AbortToken),
                        AbortToken
                    )
                )
        );

        values.Should().BeEquivalentTo(Enumerable.Range(1, 20).Select(static x => (long)x));
    }

    [Fact]
    public virtual async Task should_keep_counters_of_different_tenants_and_the_host_scope_independent()
    {
        var name = CreateName("receipt");
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        using (host.CurrentTenant.Change("tenant-a"))
        {
            for (var i = 1; i <= 3; i++)
            {
                (await host.Generator.NextAsync(name, cancellationToken: AbortToken)).Should().Be(i);
            }
        }

        using (host.CurrentTenant.Change("tenant-b"))
        {
            (await host.Generator.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1);
        }

        (await host.Generator.NextAsync(name, cancellationToken: AbortToken))
            .Should()
            .Be(1, "the host scope is its own counter");

        (await Fixture.ReadValueAsync(new SequenceKey("tenant-a", name, ""), AbortToken)).Should().Be(3);
        (await Fixture.ReadValueAsync(new SequenceKey("tenant-b", name, ""), AbortToken)).Should().Be(1);
        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_keep_partitions_of_one_name_independent()
    {
        var name = CreateName("invoice");
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        (await host.Generator.NextAsync(name, "2025", AbortToken)).Should().Be(1);
        (await host.Generator.NextAsync(name, "2025", AbortToken)).Should().Be(2);
        (await host.Generator.NextAsync(name, "2026", AbortToken)).Should().Be(1);
        (await host.Generator.NextAsync(name, cancellationToken: AbortToken))
            .Should()
            .Be(1, "no partition is its own counter");
    }

    [Fact]
    public virtual async Task should_treat_a_null_and_an_empty_partition_as_the_same_counter()
    {
        var name = CreateName("no-partition");
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        (await host.Generator.NextAsync(name, partition: null, AbortToken)).Should().Be(1);
        (await host.Generator.NextAsync(name, partition: "", AbortToken)).Should().Be(2);
    }

    [Fact]
    public virtual async Task should_treat_names_differing_only_by_case_as_different_counters()
    {
        var prefix = Guid.NewGuid().ToString("N");
        var upper = $"{prefix}-INV";
        var lower = $"{prefix}-inv";
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        (await host.Generator.NextAsync(upper, cancellationToken: AbortToken)).Should().Be(1);
        (await host.Generator.NextAsync(upper, cancellationToken: AbortToken)).Should().Be(2);
        (await host.Generator.NextAsync(lower, cancellationToken: AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_apply_the_registered_start_and_step()
    {
        var name = CreateName("stepped");
        await using var host = await Fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { Start = 1000, Step = 10 }),
            AbortToken
        );

        (await host.Generator.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1000);
        (await host.Generator.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1010);

        var range = await host.Generator.ReserveAsync(name, 3, cancellationToken: AbortToken);

        range.Should().Equal(1020L, 1030L, 1040L);
        (await host.Generator.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1050);
    }

    [Fact]
    public virtual async Task should_start_a_reservation_on_a_new_key_at_the_policy_start()
    {
        var name = CreateName("reserve-new");
        await using var host = await Fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { Start = 500, Step = 5 }),
            AbortToken
        );

        var range = await host.Generator.ReserveAsync(name, 4, cancellationToken: AbortToken);

        range.Should().Equal(500L, 505L, 510L, 515L);
        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(515);
    }

    [Fact]
    public virtual async Task should_reserve_a_consecutive_range_and_continue_after_it()
    {
        var name = CreateName("batch");
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        (await host.Generator.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1);

        var range = await host.Generator.ReserveAsync(name, 50, cancellationToken: AbortToken);

        range.First.Should().Be(2);
        range.Count.Should().Be(50);
        range.Step.Should().Be(1);
        range.Last.Should().Be(51);
        range.Should().Equal(Enumerable.Range(2, 50).Select(static x => (long)x));
        (await host.Generator.NextAsync(name, cancellationToken: AbortToken)).Should().Be(range.Last + range.Step);
    }

    [Fact]
    public virtual async Task should_never_overlap_concurrent_reservations()
    {
        var name = CreateName("batch-race");
        await using var hostA = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var ranges = await Task.WhenAll(
            Enumerable
                .Range(0, 10)
                .Select(i =>
                    Task.Run(
                        async () =>
                            await (i % 2 == 0 ? hostA : hostB).Generator.ReserveAsync(
                                name,
                                10,
                                cancellationToken: AbortToken
                            ),
                        AbortToken
                    )
                )
        );

        ranges
            .SelectMany(static range => range)
            .Should()
            .BeEquivalentTo(Enumerable.Range(1, 100).Select(static x => (long)x));
    }

    [Fact]
    public virtual async Task should_throw_and_leave_the_counter_unchanged_when_cancelled_before_the_call()
    {
        var name = CreateName("cancelled");
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await host.Generator.NextAsync(name, cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_advance_at_most_one_step_per_call_cancelled_in_flight()
    {
        // A call cancelled after its commit reached the server can still report cancellation, so a cancelled call
        // may or may not have consumed its number. What must never happen is a call advancing the counter twice or
        // a completed call's number being handed out again.
        var name = CreateName("cancel-race");
        const int attempts = 20;
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var issued = new List<long>();

        for (var i = 0; i < attempts; i++)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(i));

            try
            {
                issued.Add(await host.Generator.NextAsync(name, cancellationToken: cts.Token));
            }
            catch (OperationCanceledException)
            {
                // Expected for the calls the token beat; the counter check below covers them.
            }
        }

        var next = await host.Generator.NextAsync(name, cancellationToken: AbortToken);

        issued.Should().OnlyHaveUniqueItems();
        issued.Should().BeInAscendingOrder();
        issued.Should().AllSatisfy(value => value.Should().BeLessThan(next));
        next.Should().BeInRange(issued.Count + 1, attempts + 1);
    }

    [Fact]
    public virtual async Task should_reject_invalid_key_parts_before_any_statement()
    {
        var name = CreateName("invalid");
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        var tooLongName = async () =>
            await host.Generator.NextAsync(
                new string('n', SequenceFieldLimits.NameMaxLength + 1),
                cancellationToken: AbortToken
            );
        var blankPartition = async () => await host.Generator.NextAsync(name, "   ", AbortToken);
        var tooLongPartition = async () =>
            await host.Generator.NextAsync(
                name,
                new string('p', SequenceFieldLimits.PartitionMaxLength + 1),
                AbortToken
            );

        // A padded key part would share the unpadded counter on SQL Server, which ignores trailing spaces when
        // comparing keys, so every provider refuses it before a statement runs.
        var paddedName = async () => await host.Generator.NextAsync(name + " ", cancellationToken: AbortToken);
        var paddedPartition = async () => await host.Generator.NextAsync(name, "2026 ", AbortToken);

        await tooLongName.Should().ThrowAsync<ArgumentException>();
        await blankPartition.Should().ThrowAsync<ArgumentException>();
        await tooLongPartition.Should().ThrowAsync<ArgumentException>();
        await paddedName.Should().ThrowAsync<ArgumentException>();
        await paddedPartition.Should().ThrowAsync<ArgumentException>();

        using (host.CurrentTenant.Change(new string('t', SequenceFieldLimits.TenantIdMaxLength + 1)))
        {
            var tooLongTenant = async () => await host.Generator.NextAsync(name, cancellationToken: AbortToken);

            await tooLongTenant.Should().ThrowAsync<ArgumentException>();
        }

        using (host.CurrentTenant.Change("acme "))
        {
            var paddedTenant = async () => await host.Generator.NextAsync(name, cancellationToken: AbortToken);

            await paddedTenant.Should().ThrowAsync<ArgumentException>();
        }

        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_accept_key_parts_at_their_maximum_lengths()
    {
        var name = CreateName("max").PadRight(SequenceFieldLimits.NameMaxLength, 'n');
        var partition = new string('p', SequenceFieldLimits.PartitionMaxLength);
        var tenant = new string('t', SequenceFieldLimits.TenantIdMaxLength);
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        using (host.CurrentTenant.Change(tenant))
        {
            (await host.Generator.NextAsync(name, partition, AbortToken)).Should().Be(1);
        }

        (await Fixture.ReadValueAsync(new SequenceKey(tenant, name, partition), AbortToken)).Should().Be(1);
    }

    #endregion

    #region Gap-free mode

    [Fact]
    public virtual async Task should_give_the_next_unit_the_number_a_rolled_back_unit_took()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);

        // A committed first number puts a row in place, so a unit that ran its increment autonomously would move
        // the stored value and the next unit would receive 3 instead of 2.
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1);
            },
            AbortToken
        );

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(2);
                await unit.RollbackAsync();
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(1);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(2);
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(2);
    }

    [Fact]
    public virtual async Task should_block_the_second_unit_until_the_first_commits()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Sequences.NextAsync(name, cancellationToken: AbortToken);
            },
            AbortToken
        );

        long taken = default;
        Task<(SequencesUnit Unit, long Value)> pending = null!;
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                taken = await unit.Sequences.NextAsync(name, cancellationToken: AbortToken);

                // On a thread of its own: SQLite's driver waits for the write lock synchronously.
                pending = Task.Run(() => _TakeInSecondUnitAsync(host, name), AbortToken);
                var first = await Task.WhenAny(
                    pending,
                    // real-wait: a call blocked on a database lock raises no signal; staying pending is the check
                    Task.Delay(SequencesFixtureExtensions.BlockedObservationWindow, AbortToken)
                );

                first.Should().NotBeSameAs(pending, "the second unit waits on the row the first unit holds");
            },
            AbortToken
        );
        var (unitB, next) = await pending.WaitAsync(SequencesFixtureExtensions.ReleaseTimeout, AbortToken);
        await using var ownedB = unitB;
        await unitB.CommitAsync(AbortToken);

        taken.Should().Be(2);
        next.Should().Be(taken + 1);
        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(taken + 1);
    }

    [Fact]
    public virtual async Task should_hand_the_waiting_unit_the_number_of_a_unit_that_rolls_back_on_a_new_key()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);
        long taken = default;
        Task<(SequencesUnit Unit, long Value)> pending = null!;
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                taken = await unit.Sequences.NextAsync(name, cancellationToken: AbortToken);
                // On a thread of its own: SQLite's driver waits for the write lock synchronously.
                pending = Task.Run(() => _TakeInSecondUnitAsync(host, name), AbortToken);
                var first = await Task.WhenAny(
                    pending,
                    // real-wait: a call blocked on a database lock raises no signal; staying pending is the check
                    Task.Delay(SequencesFixtureExtensions.BlockedObservationWindow, AbortToken)
                );

                first
                    .Should()
                    .NotBeSameAs(pending, "first use of a key the first unit is creating waits for that unit");

                await unit.RollbackAsync();
            },
            AbortToken
        );
        var (unitB, next) = await pending.WaitAsync(SequencesFixtureExtensions.ReleaseTimeout, AbortToken);
        await using var ownedB = unitB;
        await unitB.CommitAsync(AbortToken);

        taken.Should().Be(1);
        next.Should().Be(1, "the rolled-back unit's number is handed out again");
        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_throw_operation_canceled_when_a_gap_free_call_waiting_on_a_row_lock_is_cancelled()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Sequences.NextAsync(name, cancellationToken: AbortToken);
            },
            AbortToken
        );

        await using var unitA = await Fixture.BeginUnitAsync(host, AbortToken);
        await unitA.Unit.Sequences.NextAsync(name, cancellationToken: AbortToken);
        await using var unitB = await Fixture.BeginUnitAsync(host, AbortToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        Task? pending = null;
        Task? blocked = null;

        try
        {
            pending = Task.Run(
                async () => await unitB.Unit.Sequences.NextAsync(name, cancellationToken: cancellation.Token),
                AbortToken
            );
            // The driver must cancel a command in flight, so cancel only once the server holds unit B's call in a wait
            // on unit A's row lock. A cancel that lands before the call reaches the server ends at its upfront token
            // check, and would pass this test without a lock wait.
            blocked = Fixture.WaitUntilBlockedAsync(unitB, unitA, probeCancellation.Token);
            var first = await Task.WhenAny(pending, blocked);

            first.Should().BeSameAs(blocked, "the call waits on the row unit A holds");
            await blocked;

            await cancellation.CancelAsync();

            // SqlClient reports the command it cancelled as a SqlException and Npgsql wraps the server's 57014 in its
            // own cancellation; either way the caller sees the cancellation, with the driver's fault as its inner
            // exception.
            var act = async () => await pending.WaitAsync(SequencesFixtureExtensions.ReleaseTimeout, AbortToken);
            var canceled = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
            canceled.CancellationToken.Should().Be(cancellation.Token);
            canceled.InnerException.Should().BeOfType(Fixture.CommandCancelledExceptionType);
        }
        finally
        {
            // Whichever step failed, end both commands before the units are disposed: unit B must not be disposed
            // while its call still waits on unit A, and the probe must not outlive the test. The first failure is the
            // one the test reports, so draining swallows what the cancelled commands throw.
            await cancellation.CancelAsync();
            await probeCancellation.CancelAsync();
            await _DrainAsync(pending, blocked);
        }
    }

    [Fact]
    public virtual async Task should_return_consecutive_values_for_sequential_calls_in_one_unit()
    {
        var name = CreateName("invoice");
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup.Policy(
                    name,
                    new SequencePolicy
                    {
                        Start = 100,
                        Step = 2,
                        Mode = SequenceMode.GapFree,
                    }
                ),
            AbortToken
        );
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(100);
                (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(102);
                (await unit.Sequences.NextAsync(name, "2026", AbortToken)).Should().Be(100);
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(102);
        (await Fixture.ReadValueAsync(new SequenceKey("", name, "2026"), AbortToken)).Should().Be(100);
    }

    [Fact]
    public virtual async Task should_key_gap_free_counters_by_the_current_tenant()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                using (host.CurrentTenant.Change("tenant-a"))
                {
                    (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1);
                    (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(2);
                }

                using (host.CurrentTenant.Change("tenant-b"))
                {
                    (await unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1);
                }
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("tenant-a", name, ""), AbortToken)).Should().Be(2);
        (await Fixture.ReadValueAsync(new SequenceKey("tenant-b", name, ""), AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_keep_an_owned_unit_replayable_after_a_gap_free_call()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Sequences.NextAsync(name, cancellationToken: AbortToken);

                unit.IsRetryPrevented.Should()
                    .BeFalse("replaying an owned unit rolls the increment back and takes it again");
            },
            AbortToken
        );
    }

    [Fact]
    public virtual async Task should_mark_an_observed_unit_non_retryable_and_commit_with_its_transaction()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);

        await using (var observed = await Fixture.EnlistUnitAsync(host, AbortToken))
        {
            (await observed.Unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(1);
            observed.Unit.IsRetryPrevented.Should().BeTrue();
            await observed.CommitAsync(AbortToken);
        }

        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(1);

        await using (var rolledBack = await Fixture.EnlistUnitAsync(host, AbortToken))
        {
            (await rolledBack.Unit.Sequences.NextAsync(name, cancellationToken: AbortToken)).Should().Be(2);
            await rolledBack.RollbackAsync();
        }

        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_refuse_a_unit_on_another_database_before_any_statement()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);

        await Fixture.RunUnitOnOtherDatabaseAsync(
            host,
            async unit =>
            {
                var act = async () => await unit.Sequences.NextAsync(name, cancellationToken: AbortToken);

                await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*database*");
                unit.State.Should().Be(UnitOfWorkState.Active, "a refusal leaves the unit usable");

                await unit.RollbackAsync();
            },
            AbortToken
        );

        await using (var observed = await Fixture.EnlistUnitOnOtherDatabaseAsync(host, AbortToken))
        {
            var act = async () => await observed.Unit.Sequences.NextAsync(name, cancellationToken: AbortToken);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*database*");
            observed.Unit.IsRetryPrevented.Should().BeFalse("a refused call never marks the unit");
        }

        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_refuse_a_unit_that_already_completed()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);
        UnitOfWorkSequences sequences = null!;
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                sequences = unit.Sequences;
            },
            AbortToken
        );

        var act = async () => await sequences.NextAsync(name, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_refuse_a_gap_free_counter_through_the_injected_generator()
    {
        var name = CreateName("invoice");
        await using var host = await CreateGapFreeHostAsync(name);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Sequences.NextAsync(name, cancellationToken: AbortToken);
            },
            AbortToken
        );

        var next = async () => await host.Generator.NextAsync(name, cancellationToken: AbortToken);
        var reserve = async () => await host.Generator.ReserveAsync(name, 5, cancellationToken: AbortToken);

        await next.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unit.Sequences*");
        await reserve.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unit.Sequences*");
        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_refuse_a_fast_counter_through_the_unit()
    {
        var name = CreateName("receipt");
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                var act = async () => await unit.Sequences.NextAsync(name, cancellationToken: AbortToken);

                await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ISequenceGenerator*");
                unit.State.Should().Be(UnitOfWorkState.Active);
                unit.IsRetryPrevented.Should().BeFalse();
            },
            AbortToken
        );
        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().BeNull();
    }

    #endregion

    #region Reported counters and document numbers

    [Fact]
    public virtual async Task should_advance_a_reported_counter_and_report_next_skipped_and_stale_values()
    {
        var name = CreateName("pos-terminal");
        await using var host = await Fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { Mode = SequenceMode.Reported }),
            AbortToken
        );

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                var sequences = unit.Sequences;

                (await sequences.AdvanceToAsync(name, 1, "terminal-1", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Next, Previous: null));
                (await sequences.AdvanceToAsync(name, 2, "terminal-1", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Next, 1));
                (await sequences.AdvanceToAsync(name, 5, "terminal-1", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Skipped, 2));
                (await sequences.AdvanceToAsync(name, 5, "terminal-1", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Stale, 5), "a replayed value changes nothing");
                (await sequences.AdvanceToAsync(name, 3, "terminal-1", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Stale, 5), "an older value never lowers the counter");
                (await sequences.AdvanceToAsync(name, 1, "terminal-2", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Next, Previous: null), "each partition counts alone");
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("", name, "terminal-1"), AbortToken)).Should().Be(5);
        (await Fixture.ReadValueAsync(new SequenceKey("", name, "terminal-2"), AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_not_create_a_row_when_a_new_reported_counter_receives_a_stale_value()
    {
        var name = CreateName("pos-stale");
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup.Policy(
                    name,
                    new SequencePolicy
                    {
                        Mode = SequenceMode.Reported,
                        Start = 100,
                        Step = 5,
                    }
                ),
            AbortToken
        );

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.AdvanceToAsync(name, 95, "terminal-0", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Stale, Previous: null));
                (await unit.Sequences.AdvanceToAsync(name, 0, "terminal-0", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Stale, Previous: null));
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("", name, "terminal-0"), AbortToken))
            .Should()
            .BeNull("a rejected first report must leave the database unchanged");

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.AdvanceToAsync(name, 100, "terminal-0", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Next, Previous: null));
                (await unit.Sequences.AdvanceToAsync(name, 95, "terminal-0", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Stale, Previous: 100));
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("", name, "terminal-0"), AbortToken)).Should().Be(100);
    }

    [Fact]
    public virtual async Task should_advance_an_existing_reported_counter_when_the_reported_value_is_at_or_below_a_raised_baseline()
    {
        var name = CreateName("pos-raised-baseline");

        // Seed an existing row at 90 under an earlier policy (baseline 85).
        await using (
            var initialHost = await Fixture.CreateHostAsync(
                setup =>
                    setup.Policy(
                        name,
                        new SequencePolicy
                        {
                            Mode = SequenceMode.Reported,
                            Start = 90,
                            Step = 5,
                        }
                    ),
                AbortToken
            )
        )
        {
            await Fixture.RunUnitAsync(
                initialHost,
                async unit =>
                {
                    (await unit.Sequences.AdvanceToAsync(name, 90, "terminal-1", AbortToken))
                        .Should()
                        .Be(new SequenceAdvance(SequenceAdvanceStatus.Next, Previous: null));
                },
                AbortToken
            );
        }

        // Raise Start to 105 (baseline 100): values 95 (Next) and 100 (Next) are at or below the new baseline, yet
        // still exceed the stored counter value of 90 and must persist.
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup.Policy(
                    name,
                    new SequencePolicy
                    {
                        Mode = SequenceMode.Reported,
                        Start = 105,
                        Step = 5,
                    }
                ),
            AbortToken
        );

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.AdvanceToAsync(name, 95, "terminal-1", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Next, Previous: 90));
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("", name, "terminal-1"), AbortToken))
            .Should()
            .Be(95, "an accepted advance below the raised baseline must update the stored row");

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.AdvanceToAsync(name, 95, "terminal-1", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Stale, Previous: 95));
                (await unit.Sequences.AdvanceToAsync(name, 100, "terminal-1", AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Next, Previous: 95));
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("", name, "terminal-1"), AbortToken)).Should().Be(100);
    }

    [Fact]
    public virtual async Task should_leave_a_reported_counter_where_it_was_when_the_unit_rolls_back()
    {
        var name = CreateName("pos-terminal");
        await using var host = await Fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { Mode = SequenceMode.Reported }),
            AbortToken
        );

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                await unit.Sequences.AdvanceToAsync(name, 1, cancellationToken: AbortToken);
            },
            AbortToken
        );

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.AdvanceToAsync(name, 2, cancellationToken: AbortToken))
                    .Status.Should()
                    .Be(SequenceAdvanceStatus.Next);
                await unit.RollbackAsync();
            },
            AbortToken
        );

        (await Fixture.ReadValueAsync(new SequenceKey("", name, ""), AbortToken)).Should().Be(1);

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                (await unit.Sequences.AdvanceToAsync(name, 2, cancellationToken: AbortToken))
                    .Should()
                    .Be(new SequenceAdvance(SequenceAdvanceStatus.Next, 1), "the device may send the same value again");
            },
            AbortToken
        );
    }

    [Fact]
    public virtual async Task should_take_gap_free_document_numbers_in_the_reset_period_with_the_template()
    {
        var name = CreateName("receipt");
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup.Policy(
                    name,
                    new SequencePolicy
                    {
                        Mode = SequenceMode.GapFree,
                        Format = "REC-{yyyy}-{seq:D6}",
                        Reset = SequenceReset.Year,
                    }
                ),
            AbortToken
        );

        SequenceNumber first = null!;
        SequenceNumber second = null!;

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                first = await unit.Sequences.NextNumberAsync(name, AbortToken);
                second = await unit.Sequences.NextNumberAsync(name, AbortToken);
            },
            AbortToken
        );

        var year = first.IssuedOn.Year.ToString(CultureInfo.InvariantCulture);
        first.Value.Should().Be(1);
        first.Partition.Should().Be(year);
        first.Text.Should().Be($"REC-{year}-000001");
        second.Text.Should().Be($"REC-{year}-000002");
        (await Fixture.ReadValueAsync(new SequenceKey("", name, year), AbortToken)).Should().Be(2);
    }

    [Fact]
    public virtual async Task should_refuse_each_counter_through_the_entry_points_of_other_modes()
    {
        var (reported, gapFree) = (CreateName("pos-terminal"), CreateName("receipt"));
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup
                    .Policy(reported, new SequencePolicy { Mode = SequenceMode.Reported })
                    .Policy(gapFree, new SequencePolicy { Mode = SequenceMode.GapFree }),
            AbortToken
        );

        var generated = async () => await host.Generator.NextNumberAsync(reported, AbortToken);
        await generated.Should().ThrowAsync<InvalidOperationException>();

        await Fixture.RunUnitAsync(
            host,
            async unit =>
            {
                var taken = async () => await unit.Sequences.NextAsync(reported, cancellationToken: AbortToken);
                var advanced = async () =>
                    await unit.Sequences.AdvanceToAsync(gapFree, 1, cancellationToken: AbortToken);

                await taken.Should().ThrowAsync<InvalidOperationException>();
                await advanced.Should().ThrowAsync<InvalidOperationException>();
                unit.IsRetryPrevented.Should().BeFalse("a refused call runs no statement");
                await unit.RollbackAsync();
            },
            AbortToken
        );
    }

    #endregion

    #region Inspection

    [Fact]
    public virtual async Task should_leave_every_counter_unchanged_when_inspecting()
    {
        var tenant = CreateName("tenant");
        var (fast, gapFree, unused) = (CreateName("receipt"), CreateName("invoice"), CreateName("unused"));
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup
                    .Policy(gapFree, new SequencePolicy { Mode = SequenceMode.GapFree })
                    .Policy(unused, new SequencePolicy { Mode = SequenceMode.GapFree }),
            AbortToken
        );

        using (host.CurrentTenant.Change(tenant))
        {
            await host.Generator.NextAsync(fast, cancellationToken: AbortToken);
            await host.Generator.NextAsync(fast, "2026", AbortToken);
            await host.Generator.NextAsync(fast, "2026", AbortToken);

            await Fixture.RunUnitAsync(
                host,
                async unit =>
                {
                    await unit.Sequences.NextAsync(gapFree, cancellationToken: AbortToken);
                },
                AbortToken
            );
        }

        var inspector = host.Inspector;

        for (var round = 0; round < 2; round++)
        {
            await inspector.ListCountersAsync(new SequenceCounterQuery { TenantId = tenant }, AbortToken);
            await inspector.ListCountersAsync(
                new SequenceCounterQuery
                {
                    TenantId = tenant,
                    Mode = SequenceMode.GapFree,
                    CurrentPartitionsOnly = true,
                },
                AbortToken
            );
            await inspector.ListPartitionsAsync(
                new SequencePartitionQuery { TenantId = tenant, Name = fast },
                AbortToken
            );
            await inspector.ListPartitionsAsync(
                new SequencePartitionQuery { TenantId = tenant, Name = unused },
                AbortToken
            );
            await inspector.GetSummaryAsync(new SequenceSummaryQuery { TenantId = tenant }, AbortToken);
        }

        (await Fixture.ReadValueAsync(new SequenceKey(tenant, fast, ""), AbortToken)).Should().Be(1);
        (await Fixture.ReadValueAsync(new SequenceKey(tenant, fast, "2026"), AbortToken)).Should().Be(2);
        (await Fixture.ReadValueAsync(new SequenceKey(tenant, gapFree, ""), AbortToken)).Should().Be(1);
        (await Fixture.ReadValueAsync(new SequenceKey(tenant, unused, ""), AbortToken))
            .Should()
            .BeNull("reading a registered name that has no row creates none");
    }

    [Fact]
    public virtual async Task should_page_counters_in_key_order_with_no_duplicate_and_no_gap()
    {
        var tenant = CreateName("tenant");
        var prefix = CreateName("page");
        var names = Enumerable.Range(0, 7).Select(i => $"{prefix}-{i}").ToList();
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        using (host.CurrentTenant.Change(tenant))
        {
            foreach (var name in names)
            {
                await host.Generator.NextAsync(name, cancellationToken: AbortToken);
            }
        }

        var pages = new List<SequenceCounterPage>();
        SequenceKey? after = null;

        do
        {
            var page = await host.Inspector.ListCountersAsync(
                new SequenceCounterQuery
                {
                    TenantId = tenant,
                    After = after,
                    Limit = 3,
                },
                AbortToken
            );
            pages.Add(page);
            after = page.Next;
        } while (after is not null && pages.Count < 5);

        pages.Select(static p => p.Items.Count).Should().Equal(3, 3, 1);
        pages[^1].Next.Should().BeNull();
        var keys = pages.SelectMany(static p => p.Items).Select(static c => c.Key).ToList();
        var expected = names.Order(StringComparer.Ordinal).Select(name => new SequenceKey(tenant, name, "")).ToList();
        keys.Should().Equal(expected);
    }

    [Fact]
    public virtual async Task should_filter_counters_by_tenant_name_search_and_mode()
    {
        var tenant = CreateName("tenant");
        var otherTenant = CreateName("tenant");
        var (fast, gapFree, reported) = (CreateName("receipt"), CreateName("invoice"), CreateName("terminal"));
        var searchable = "FIND-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        var accented = "ÉTAT-" + Guid.NewGuid().ToString("N");
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup
                    .Policy(gapFree, new SequencePolicy { Mode = SequenceMode.GapFree })
                    .Policy(reported, new SequencePolicy { Mode = SequenceMode.Reported }),
            AbortToken
        );

        using (host.CurrentTenant.Change(tenant))
        {
            await host.Generator.NextAsync(fast, cancellationToken: AbortToken);
            await host.Generator.NextAsync(searchable, cancellationToken: AbortToken);
            await host.Generator.NextAsync(accented, cancellationToken: AbortToken);

            await Fixture.RunUnitAsync(
                host,
                async unit =>
                {
                    await unit.Sequences.NextAsync(gapFree, cancellationToken: AbortToken);
                    await unit.Sequences.AdvanceToAsync(reported, 5, "device-1", AbortToken);
                },
                AbortToken
            );
        }

        using (host.CurrentTenant.Change(otherTenant))
        {
            await host.Generator.NextAsync(fast, cancellationToken: AbortToken);
        }

        var inspector = host.Inspector;

        async Task<IEnumerable<string>> namesAsync(SequenceCounterQuery query)
        {
            var page = await inspector.ListCountersAsync(query, AbortToken);

            return page.Items.Select(static c => c.Key.Name);
        }

        (await namesAsync(new SequenceCounterQuery { TenantId = tenant }))
            .Should()
            .BeEquivalentTo(fast, searchable, accented, gapFree, reported);
        (await namesAsync(new SequenceCounterQuery { TenantId = tenant, Name = gapFree }))
            .Should()
            .BeEquivalentTo(gapFree);
        (await namesAsync(new SequenceCounterQuery { Search = searchable.ToLowerInvariant()[5..] }))
            .Should()
            .BeEquivalentTo([searchable], "the search ignores ASCII case and spans every tenant");
        (await namesAsync(new SequenceCounterQuery { Search = accented }))
            .Should()
            .BeEquivalentTo([accented], "a non-ASCII letter matches as typed on every engine");
        (await namesAsync(new SequenceCounterQuery { Search = "ét" + accented[2..].ToUpperInvariant() }))
            .Should()
            .BeEmpty("a non-ASCII letter's case is never folded, on any engine");
        (await namesAsync(new SequenceCounterQuery { Search = "É" + accented[1..].ToLowerInvariant() }))
            .Should()
            .BeEquivalentTo([accented], "ASCII letters beside a non-ASCII one still ignore case");
        (await namesAsync(new SequenceCounterQuery { TenantId = tenant, Search = "FIND%" }))
            .Should()
            .BeEmpty("wildcards in the search match only themselves");
        (await namesAsync(new SequenceCounterQuery { Search = otherTenant.ToUpperInvariant() }))
            .Should()
            .BeEquivalentTo([fast], "the search also matches the tenant id");
        (await namesAsync(new SequenceCounterQuery { TenantId = tenant, Mode = SequenceMode.GapFree }))
            .Should()
            .BeEquivalentTo(gapFree);
        (await namesAsync(new SequenceCounterQuery { TenantId = tenant, Mode = SequenceMode.Reported }))
            .Should()
            .BeEquivalentTo(reported);
        (await namesAsync(new SequenceCounterQuery { TenantId = tenant, Mode = SequenceMode.Fast }))
            .Should()
            .BeEquivalentTo([fast, searchable, accented], "names with no registered policy take the fast default");
    }

    [Fact]
    public virtual async Task should_keep_only_current_partitions_of_resetting_policies_and_every_partition_of_the_others()
    {
        var tenant = CreateName("tenant");
        var (monthly, device) = (CreateName("monthly"), CreateName("device"));
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 9, 0, 0, TimeSpan.Zero));
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup
                    .Policy(monthly, new SequencePolicy { Reset = SequenceReset.Month, Format = "M-{yyyy}{MM}-{seq}" })
                    .Policy(device, new SequencePolicy { Mode = SequenceMode.Reported }),
            services => services.AddSingleton<TimeProvider>(clock),
            AbortToken
        );

        using (host.CurrentTenant.Change(tenant))
        {
            await host.Generator.NextAsync(monthly, "2026-09", AbortToken);
            (await host.Generator.NextNumberAsync(monthly, AbortToken)).Partition.Should().Be("2026-10");

            await Fixture.RunUnitAsync(
                host,
                async unit =>
                {
                    await unit.Sequences.AdvanceToAsync(device, 1, "dev-1", AbortToken);
                    await unit.Sequences.AdvanceToAsync(device, 1, "dev-2", AbortToken);
                },
                AbortToken
            );
        }

        var all = await host.Inspector.ListCountersAsync(new SequenceCounterQuery { TenantId = tenant }, AbortToken);
        var current = await host.Inspector.ListCountersAsync(
            new SequenceCounterQuery { TenantId = tenant, CurrentPartitionsOnly = true },
            AbortToken
        );

        all.Items.Where(static c => !c.IsCurrentPartition)
            .Select(static c => c.Key)
            .Should()
            .Equal(new SequenceKey(tenant, monthly, "2026-09"));
        current
            .Items.Select(static c => c.Key)
            .Should()
            .BeEquivalentTo([
                new SequenceKey(tenant, monthly, "2026-10"),
                new SequenceKey(tenant, device, "dev-1"),
                new SequenceKey(tenant, device, "dev-2"),
            ]);
    }

    [Fact]
    public virtual async Task should_list_partitions_newest_first_marking_the_current_one()
    {
        var tenant = CreateName("tenant");
        var monthly = CreateName("monthly");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 9, 0, 0, TimeSpan.Zero));
        await using var host = await Fixture.CreateHostAsync(
            setup => setup.Policy(monthly, new SequencePolicy { Reset = SequenceReset.Month }),
            services => services.AddSingleton<TimeProvider>(clock),
            AbortToken
        );

        using (host.CurrentTenant.Change(tenant))
        {
            for (var month = 7; month <= 9; month++)
            {
                for (var i = 0; i < month; i++)
                {
                    await host.Generator.NextAsync(monthly, $"2026-{month:D2}", AbortToken);
                }
            }

            await host.Generator.NextNumberAsync(monthly, AbortToken);
        }

        var first = await host.Inspector.ListPartitionsAsync(
            new SequencePartitionQuery
            {
                TenantId = tenant,
                Name = monthly,
                Limit = 2,
            },
            AbortToken
        );
        var second = await host.Inspector.ListPartitionsAsync(
            new SequencePartitionQuery
            {
                TenantId = tenant,
                Name = monthly,
                Before = first.Next,
                Limit = 2,
            },
            AbortToken
        );

        first
            .Items.Select(static c => (c.Key.Partition, c.Value, c.IsCurrentPartition))
            .Should()
            .Equal(("2026-10", 1L, true), ("2026-09", 9L, false));
        first.Next.Should().Be("2026-09");
        second
            .Items.Select(static c => (c.Key.Partition, c.Value, c.IsCurrentPartition))
            .Should()
            .Equal(("2026-08", 8L, false), ("2026-07", 7L, false));
        second.Next.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_count_counters_by_mode_and_report_the_next_reset()
    {
        var tenant = CreateName("tenant");
        var (fast, gapFree, reported) = (CreateName("receipt"), CreateName("invoice"), CreateName("terminal"));
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 9, 0, 0, TimeSpan.Zero));
        var yearly = new SequencePolicy { Mode = SequenceMode.GapFree, Reset = SequenceReset.Year };
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup.Policy(gapFree, yearly).Policy(reported, new SequencePolicy { Mode = SequenceMode.Reported }),
            services => services.AddSingleton<TimeProvider>(clock),
            AbortToken
        );

        using (host.CurrentTenant.Change(tenant))
        {
            await host.Generator.NextAsync(fast, "a", AbortToken);
            await host.Generator.NextAsync(fast, "b", AbortToken);

            await Fixture.RunUnitAsync(
                host,
                async unit =>
                {
                    await unit.Sequences.NextNumberAsync(gapFree, AbortToken);
                    await unit.Sequences.AdvanceToAsync(reported, 3, cancellationToken: AbortToken);
                },
                AbortToken
            );
        }

        var summary = await host.Inspector.GetSummaryAsync(new SequenceSummaryQuery { TenantId = tenant }, AbortToken);
        var current = await host.Inspector.GetSummaryAsync(
            new SequenceSummaryQuery
            {
                TenantId = tenant,
                CurrentPartitionsOnly = true,
                Search = gapFree,
            },
            AbortToken
        );

        summary
            .Should()
            .Be(
                new SequenceCounterSummary
                {
                    Total = 4,
                    Fast = 2,
                    GapFree = 1,
                    Reported = 1,
                    Capped = false,
                    NextResetAt = yearly.NextResetAt(clock.GetUtcNow()),
                }
            );
        current.Total.Should().Be(1);
        current.GapFree.Should().Be(1);
    }

    [Fact]
    public virtual async Task should_stop_counting_at_the_cap_and_report_it()
    {
        var tenant = CreateName("tenant");
        var name = CreateName("capped");
        await using var host = await Fixture.CreateHostAsync(cancellationToken: AbortToken);

        using (host.CurrentTenant.Change(tenant))
        {
            for (var i = 0; i < 5; i++)
            {
                await host.Generator.NextAsync(name, $"p{i}", AbortToken);
            }
        }

        var reader = host.Services.GetRequiredService<ISequenceCounterReader>();

        SequenceCounterCountRequest request(int cap) =>
            new()
            {
                Filter = new SequenceCounterFilter { TenantId = tenant },
                Modes = new SequenceModeNames { DefaultMode = SequenceMode.Fast },
                Cap = cap,
            };

        (await reader.CountAsync(request(3), AbortToken)).Should().Be(new SequenceCounterCounts(3, 3, 0, 0, true));
        (await reader.CountAsync(request(5), AbortToken)).Should().Be(new SequenceCounterCounts(5, 5, 0, 0, false));
    }

    [Fact]
    public virtual async Task should_show_the_last_formatted_number_and_when_the_counter_changed()
    {
        var tenant = CreateName("tenant");
        var name = CreateName("receipt");
        await using var host = await Fixture.CreateHostAsync(
            setup =>
                setup.Policy(name, new SequencePolicy { Format = "R-{yyyy}-{seq:D4}", Reset = SequenceReset.Year }),
            AbortToken
        );

        SequenceNumber last;

        using (host.CurrentTenant.Change(tenant))
        {
            await host.Generator.NextNumberAsync(name, AbortToken);
            last = await host.Generator.NextNumberAsync(name, AbortToken);
        }

        var counter = (
            await host.Inspector.ListCountersAsync(
                new SequenceCounterQuery { TenantId = tenant, Name = name },
                AbortToken
            )
        )
            .Items.Should()
            .ContainSingle()
            .Subject;

        counter.Key.Should().Be(new SequenceKey(tenant, name, last.Partition!));
        counter.Value.Should().Be(2);
        counter.LastNumber.Should().Be(last.Text);
        counter.IsCurrentPartition.Should().BeTrue();
        counter.UpdatedAt.Should().NotBe(default);
        counter.NextResetAt.Should().BeAfter(counter.UpdatedAt);
    }

    #endregion

    /// <summary>Builds a host on which <paramref name="name" /> is registered as a gap-free counter.</summary>
    protected ValueTask<SequencesHost> CreateGapFreeHostAsync(string name)
    {
        return Fixture.CreateHostAsync(
            setup => setup.Policy(name, new SequencePolicy { Mode = SequenceMode.GapFree }),
            AbortToken
        );
    }

    /// <summary>Returns a counter name no other test uses.</summary>
    /// <summary>
    /// Begins a second unit and takes the next number in it, as one pending call. The unit begins inside the call
    /// because an engine with one database write lock (SQLite) blocks the second unit at its begin rather than at the
    /// row; either way the call completes only once the first unit ends.
    /// </summary>
    private static async Task _DrainAsync(params Task?[] tasks)
    {
        await Task.WhenAll(tasks.OfType<Task>())
            .WaitAsync(SequencesFixtureExtensions.ReleaseTimeout)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task<(SequencesUnit Unit, long Value)> _TakeInSecondUnitAsync(SequencesHost host, string name)
    {
        var unit = await Fixture.BeginUnitAsync(host, AbortToken);

        try
        {
            return (unit, await unit.Unit.Sequences.NextAsync(name, cancellationToken: AbortToken));
        }
        catch
        {
            await unit.DisposeAsync();

            throw;
        }
    }

    protected static string CreateName(string prefix)
    {
        return $"{prefix}-{Guid.NewGuid():N}";
    }
}
