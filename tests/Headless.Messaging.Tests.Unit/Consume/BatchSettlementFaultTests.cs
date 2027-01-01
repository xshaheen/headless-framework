// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.Retry;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests.Consume;

/// <summary>
/// The batch executor when the store refuses or fails a row write around the handler: a refused lease, a success or
/// failure write that throws or refuses a row, a transactional attempt that does not commit, and a host that stops
/// mid-batch. Each test runs the real executor over rows admitted straight into the simulated store, with a circuit
/// that records how every row's half-open probe was settled.
/// </summary>
public sealed class BatchSettlementFaultTests : TestBase
{
    private static readonly TimeSpan _RetryDelay = TimeSpan.FromSeconds(5);

    // Just above the worst-case publish burst startup accepts, so a test steps few polls to the end of a lease.
    private static readonly TimeSpan _DispatchTimeout = TimeSpan.FromSeconds(40);

    // Past every recovery a test steps to, and short of the quiet host's next retry pickup. A test finds the stuck write
    // by this wait, so it must differ from every wait the host arms itself, such as the five minutes between cleanups.
    private static readonly TimeSpan _StuckWrite = TimeSpan.FromMinutes(7);

    private readonly BatchExecutionProbe _probe = new();
    private readonly StateWrites _states = new();
    private readonly ScriptedInboxTransactionRunner _runner = new();
    private readonly ICircuitBreakerStateManager _circuit = Substitute.For<ICircuitBreakerStateManager>();

    [Fact]
    public async Task should_run_only_the_rows_the_bulk_lease_granted_and_leave_a_refused_row_untouched()
    {
        // given: another host holds m-2, so the bulk lease refuses it
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        host.Faults.RefuseStoreRows(StorageOperation.LeaseReceivesAndReserveAttempts, [rows[1].StorageId]);
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: the handler ran the other two, and m-2 was neither reserved, run, nor written
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().Equal("m-1", "m-3");
        rows[1].InlineAttempts.Should().Be(0);
        var refused = _Row(await _RowsAsync(host), "m-2");
        refused.StatusName.Should().NotBe(StatusName.Succeeded);
        refused.Retries.Should().Be(0);
        refused.LockedUntil.Should().BeNull();
        _states.Of(rows[1]).Should().BeEmpty();

        // then: its probe was given back, every row's probe was released once, and at most one outcome was reported
        _circuit.Received(1).ReleaseHalfOpenProbe(Arg.Any<string>(), rows[1].ProbeEpoch);
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().BeLessThanOrEqualTo(1);
    }

    [Fact]
    public async Task should_leave_every_row_uncharged_for_the_retry_pickup_when_the_success_write_fails()
    {
        // given: the store drops the connection on the success write
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        host.Faults.FailStore(StorageOperation.ChangeReceiveRetryStates);
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: nothing more was written, so no row was charged, ended, or let go before its lease ends
        _probe.Calls.Should().ContainSingle();
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryStates).Should().Be(1);
        host.Storage.CallsFinished(StorageOperation.ReleaseReceiveLeases).Should().Be(0);
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row =>
                row.StatusName == StatusName.Scheduled && row.Retries == 0 && row.LockedUntil != null
            );
        _probe.Terminal.Should().BeEmpty();
        _states.All.Should().BeEmpty();

        // then: the handler's work is no consumer failure, so the circuit heard none
        await _circuit
            .DidNotReceive()
            .ReportFailureAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<Exception>(), Arg.Any<CancellationToken>());
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().BeLessThanOrEqualTo(1);
    }

    [Fact]
    public async Task should_not_report_a_row_completed_when_the_success_write_refuses_it()
    {
        // given: another writer moved m-2 on, so the success write refuses it
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        host.Faults.RefuseStoreRows(StorageOperation.ChangeReceiveRetryStates, [rows[1].StorageId]);
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: only the rows the write applied to are reported succeeded
        _states.Of(rows[0]).Should().Equal(StatusName.Succeeded);
        _states.Of(rows[2]).Should().Equal(StatusName.Succeeded);
        _states.Of(rows[1]).Should().BeEmpty();
        _Row(await _RowsAsync(host), "m-2").StatusName.Should().NotBe(StatusName.Succeeded);
    }

    [Fact]
    public async Task should_charge_a_failed_member_once_when_the_durable_failure_write_then_throws()
    {
        // given: the handler fails m-2 under a policy with no immediate retries, and the failure write then throws a
        // fault that is not transient
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new TimeoutException("dependency timed out"));
            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        host.Faults.FailStore(
            StorageOperation.ChangeReceiveRetryStates,
            onCall: 2,
            new InvalidOperationException("the failure write was rejected")
        );
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: m-2 is charged its attempt exactly once with the handler's exception, waits for its delayed retry,
        // and the circuit hears success because two of three rows completed
        var failed = _Row(await _RowsAsync(host), "m-2");
        failed.Retries.Should().Be(1);
        failed.NextRetryAt.Should().NotBeNull();
        failed.LockedUntil.Should().BeNull();
        failed.Content.Should().Contain(nameof(TimeoutException));
        failed.Content.Should().NotContain(nameof(InvalidOperationException));
        rows[1].ExceptionInfo.Should().Contain("dependency timed out");
        await _circuit
            .Received(1)
            .ReportSuccessAsync(Arg.Any<string>(), rows[0].ProbeEpoch, Arg.Any<CancellationToken>());
        await _circuit
            .DidNotReceive()
            .ReportFailureAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<Exception>(), Arg.Any<CancellationToken>());
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().Be(1);
    }

    [Fact]
    public async Task should_keep_a_failed_member_charged_once_when_its_durable_failure_write_lands_but_loses_its_reply()
    {
        // given: the handler fails m-2 under a policy with no immediate retries, and the failure write lands in the
        // store before its reply is lost, so the executor sees a transient fault after m-2 was already charged
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new TimeoutException("dependency timed out"));
            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        host.Faults.LoseStoreReply(StorageOperation.ChangeReceiveRetryStates, onCall: 2);
        var startedAt = host.Clock.GetUtcNow();
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: the follow-up write reached the store and was refused, so m-2 keeps the one charge and the delayed
        // retry the landed write gave it, instead of being charged again or handed back as unspent
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryStates).Should().Be(3);
        var stored = await _RowsAsync(host);
        var failed = _Row(stored, "m-2");
        failed.Retries.Should().Be(1);
        failed.Content.Should().Contain(nameof(TimeoutException));
        rows[1].ExceptionInfo.Should().Contain("dependency timed out");
        // The landed write's delayed retry, jittered; a hand-back would have made it due within about a second.
        failed
            .NextRetryAt.Should()
            .BeCloseTo(startedAt + _RetryDelay, _RetryDelay * FailurePolicyDefinition.JitterFraction);
        failed.LockedUntil.Should().BeNull();
        _states.Of(rows[1]).Should().BeEmpty();

        // then: the consumed members hold the one success the first write gave them
        foreach (var id in new[] { "m-1", "m-3" })
        {
            var consumed = _Row(stored, id);
            consumed.StatusName.Should().Be(StatusName.Succeeded);
            consumed.Retries.Should().Be(0);
            consumed.LockedUntil.Should().BeNull();
        }

        _states.Of(rows[0]).Should().Equal(StatusName.Succeeded);
        _states.Of(rows[2]).Should().Equal(StatusName.Succeeded);
        await _circuit
            .Received(1)
            .ReportSuccessAsync(Arg.Any<string>(), rows[0].ProbeEpoch, Arg.Any<CancellationToken>());
        await _circuit
            .DidNotReceive()
            .ReportFailureAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<Exception>(), Arg.Any<CancellationToken>());
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().Be(1);
    }

    [Fact]
    public async Task should_end_a_permanently_failed_member_when_the_first_durable_failure_write_throws()
    {
        // given: the handler fails m-2 with a built-in permanent exception and the first failure write throws
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new ArgumentException("bad payload", nameof(batch)));
            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        host.Faults.FailStore(
            StorageOperation.ChangeReceiveRetryStates,
            onCall: 2,
            new SimulatedStoreException("transient write failure")
        );
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: the retried failure write ends m-2 as Failed with its original permanent exception
        var stored = await _RowsAsync(host);
        var failed = _Row(stored, "m-2");
        failed.StatusName.Should().Be(StatusName.Failed);
        failed.NextRetryAt.Should().BeNull();
        failed.LockedUntil.Should().BeNull();
        failed.Content.Should().Contain(nameof(ArgumentException));
        rows[1].ExceptionInfo.Should().Contain("bad payload");
        _probe.Terminal.Should().ContainSingle().Which.StorageId.Should().Be(rows[1].StorageId);

        _Row(stored, "m-1").StatusName.Should().Be(StatusName.Succeeded);
        _Row(stored, "m-3").StatusName.Should().Be(StatusName.Succeeded);
        await _circuit
            .Received(1)
            .ReportSuccessAsync(Arg.Any<string>(), rows[0].ProbeEpoch, Arg.Any<CancellationToken>());
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().Be(1);
    }

    [Fact]
    public async Task should_abandon_only_the_failed_member_and_report_handler_outcome_when_both_durable_failure_writes_throw()
    {
        // given: the handler fails m-2 and both attempts to write its failure throw
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new TimeoutException("dependency timed out"));
            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        host.Faults.FailStore(
            StorageOperation.ChangeReceiveRetryStates,
            onCall: 2,
            new SimulatedStoreException("first failure write failed")
        );
        host.Faults.FailStore(
            StorageOperation.ChangeReceiveRetryStates,
            onCall: 3,
            new SimulatedStoreException("second failure write failed")
        );
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: m-2 is released unleased while keeping its reserved attempt; m-1 and m-3 stay Succeeded untouched
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryStates).Should().Be(3);
        host.Storage.CallsFinished(StorageOperation.ReleaseReceiveLeases).Should().Be(1);
        var stored = await _RowsAsync(host);
        var failed = _Row(stored, "m-2");
        failed.StatusName.Should().Be(StatusName.Scheduled);
        failed.LockedUntil.Should().BeNull();

        foreach (var consumedRow in new[] { rows[0], rows[2] })
        {
            consumedRow.Retries.Should().Be(0);
            consumedRow.PreEntryFailures.Should().Be(0);
        }

        _Row(stored, "m-1").StatusName.Should().Be(StatusName.Succeeded);
        _Row(stored, "m-3").StatusName.Should().Be(StatusName.Succeeded);
        await _circuit
            .Received(1)
            .ReportSuccessAsync(Arg.Any<string>(), rows[0].ProbeEpoch, Arg.Any<CancellationToken>());
        await _circuit
            .DidNotReceive()
            .ReportFailureAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<Exception>(), Arg.Any<CancellationToken>());
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().Be(1);
    }

    [Fact]
    public async Task should_give_each_failed_member_the_wait_its_own_failure_asks_for()
    {
        // given: m-1 and m-2 are rate limited for different waits, and m-3 fails without one
        _probe.Behavior = static (batch, _, _) =>
        {
            if (batch.Messages.Count == 3)
            {
                batch.Fail(batch.Messages[0], new RateLimitedException(Error.RateLimited(TimeSpan.FromSeconds(90))));
                batch.Fail(batch.Messages[1], new RateLimitedException(Error.RateLimited(TimeSpan.FromMinutes(5))));
                batch.Fail(batch.Messages[2], new TimeoutException("dependency timed out"));
            }

            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync(static consumer =>
            consumer.FailurePolicy(static policy =>
                policy.Immediate(1).Delayed(1, _RetryDelay, TimeSpan.FromMinutes(15))
            )
        );
        var rows = await _AdmitAsync(host, 3);
        var startedAt = host.Clock.GetUtcNow();
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: only m-3 takes the immediate retry; the others wait what each one's provider asked for
        _probe.Calls.Should().HaveCount(2);
        _probe.Calls[^1].Ids.Should().Equal("m-3");
        var stored = await _RowsAsync(host);
        _Row(stored, "m-1").NextRetryAt.Should().Be(startedAt + TimeSpan.FromSeconds(90));
        _Row(stored, "m-2").NextRetryAt.Should().Be(startedAt + TimeSpan.FromMinutes(5));
        _Row(stored, "m-3").StatusName.Should().Be(StatusName.Succeeded);
    }

    [Fact]
    public async Task should_not_retry_a_failed_member_inline_when_its_durable_failure_write_was_refused()
    {
        // given: the handler fails m-2 under a policy with an immediate retry, and the failure write refuses m-2
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new TimeoutException("dependency timed out"));
            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync(static consumer =>
            consumer.FailurePolicy(static policy => policy.Immediate(1).Delayed(1, _RetryDelay, _RetryDelay))
        );
        var rows = await _AdmitAsync(host, 3);
        host.Faults.RefuseStoreRows(StorageOperation.ChangeReceiveRetryStates, [rows[1].StorageId], onCall: 2);
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: m-2 was refused by storage, so it does not run a second inline attempt
        _probe.Calls.Should().ContainSingle();
    }

    [Guarantee("MSG-CONSUME-12")]
    [Fact]
    public async Task should_run_only_the_failed_member_on_another_host_when_the_first_died_before_the_failure_write()
    {
        // given: a host that died after it stored the successes of m-1 and m-3 and before it stored m-2's failure
        await using var dead = await _StartAsync();
        await using var executor = _Executor(dead);
        await using var stuck = await _DieBetweenTheWritesAsync(dead, executor);
        var recovering = new BatchExecutionProbe();
        await using var host = await _StartBesideAsync(dead, recovering);

        // when, then: while the dead host's lease lasts, the other host leaves m-2 alone
        await host.RunForAsync(_DispatchTimeout - PipelineHosts.PollInterval, AbortToken);
        _Row(await _RowsAsync(host), "m-2").Retries.Should().Be(0);
        recovering.Calls.Should().BeEmpty();

        // when: the lease ends, and the delayed retry the spent attempt leads to falls due
        await host.RunRetryPickupsUntilAsync(recovering.WhenCalledAsync(1), polls: 20, AbortToken);

        // then: the handler ran m-2 alone, once, and m-2 carries the charge of the attempt the dead host spent
        recovering.Calls.Should().ContainSingle().Which.Ids.Should().Equal("m-2");
        var stored = await _RowsAsync(host);
        var recovered = _Row(stored, "m-2");
        recovered.StatusName.Should().Be(StatusName.Succeeded);
        recovered.Retries.Should().Be(1);
        recovered.LockedUntil.Should().BeNull();
        stored.Should().HaveCount(3).And.OnlyContain(static row => row.StatusName == StatusName.Succeeded);
        recovering.Terminal.Should().BeEmpty();

        // then: nothing runs a second time, and the write that never landed is refused once it does
        dead.Advance(_StuckWrite);
        await host.WithinBoundAsync(stuck.Attempt, AbortToken);
        recovering.Calls.Should().ContainSingle();
        _probe.Calls.Should().ContainSingle();
        var last = _Row(await _RowsAsync(host), "m-2");
        last.StatusName.Should().Be(StatusName.Succeeded);
        last.Retries.Should().Be(1);
    }

    [Guarantee("MSG-CONSUME-12")]
    [Fact]
    public async Task should_count_the_attempt_a_dead_host_spent_on_a_failed_member_toward_its_retry_budget()
    {
        // given: a policy of two attempts, and a host that died after it stored the successes of m-1 and m-3 and before
        // it stored m-2's failure, so one attempt is left
        await using var dead = await _StartAsync();
        await using var executor = _Executor(dead);
        await using var stuck = await _DieBetweenTheWritesAsync(dead, executor);
        var recovering = new BatchExecutionProbe
        {
            Behavior = static (batch, _, _) =>
            {
                batch.Fail(batch.Messages[0], new TimeoutException("dependency still timed out"));
                return ValueTask.CompletedTask;
            },
        };
        await using var host = await _StartBesideAsync(dead, recovering);

        // when: the dead host's lease ends, and m-2 fails again on the other host
        await host.RunForAsync(_DispatchTimeout - PipelineHosts.PollInterval, AbortToken);
        recovering.Calls.Should().BeEmpty("the dead host's lease lasts");
        await host.RunRetryPickupsUntilAsync(recovering.WhenTerminalAsync(1), polls: 20, AbortToken);

        // then: that was m-2's last attempt, so it ends Failed, and the batch's successes stay
        recovering.Calls.Should().ContainSingle().Which.Ids.Should().Equal("m-2");
        var stored = await _RowsAsync(host);
        var ended = _Row(stored, "m-2");
        ended.StatusName.Should().Be(StatusName.Failed);
        ended.NextRetryAt.Should().BeNull();
        ended.LockedUntil.Should().BeNull();
        _Row(stored, "m-1").StatusName.Should().Be(StatusName.Succeeded);
        _Row(stored, "m-3").StatusName.Should().Be(StatusName.Succeeded);

        // then: it ends once, also after later pickups and once the write that never landed is refused
        await host.RunForAsync(_RetryDelay * 2, AbortToken);
        dead.Advance(_StuckWrite);
        await host.WithinBoundAsync(stuck.Attempt, AbortToken);
        recovering.Calls.Should().ContainSingle();
        recovering.Terminal.Should().ContainSingle().Which.StorageId.Should().Be(ended.StorageId);
        _probe.Calls.Should().ContainSingle();
        _probe.Terminal.Should().BeEmpty();
        _Row(await _RowsAsync(host), "m-2").StatusName.Should().Be(StatusName.Failed);
    }

    [Fact]
    public async Task should_charge_a_failed_member_once_when_the_transactional_attempt_then_fails_to_commit()
    {
        // given: the handler fails m-2 under a policy with no immediate retries, and its own writes then fail to flush
        // with a fault that is not transient, so the attempt rolls back
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new TimeoutException("dependency timed out"));
            return ValueTask.CompletedTask;
        };
        _runner.FaultAfterHandler = static _ => new InvalidOperationException("a unique constraint was violated");
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        await using var executor = _Executor(host, _TransactionalOptions());

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: the thrown attempt charges every row once, m-2 included, and none stays leased
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row => row.Retries == 1 && row.NextRetryAt != null && row.LockedUntil == null);
    }

    [Fact]
    public async Task should_hand_back_a_failed_member_when_the_transactional_attempt_then_hits_a_transient_fault()
    {
        // given: the handler fails m-2 under a policy with no immediate retries, and the store then drops the
        // connection before the attempt commits
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new TimeoutException("dependency timed out"));
            return ValueTask.CompletedTask;
        };
        _runner.FaultAfterHandler = static _ => new SimulatedStoreException("the connection dropped");
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        await using var executor = _Executor(host, _TransactionalOptions());

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: every row, m-2 included, is handed back unspent and due again, none left leased
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row => row.Retries == 0 && row.NextRetryAt != null && row.LockedUntil == null);
        rows.Should().OnlyContain(row => _states.Of(row).SequenceEqual(new StatusName?[] { StatusName.Scheduled }));
        rows.Should().OnlyContain(static row => row.PreEntryFailures == 1);
    }

    [Fact]
    public async Task should_charge_a_transactional_batch_once_its_post_handler_fault_outlasts_the_pre_entry_bound()
    {
        // given: the handler returns, and its writes fail to flush with a transient fault on every pass; two hand-backs
        // are allowed before the attempt is charged
        _runner.FaultAfterHandler = static _ => new SimulatedStoreException("the flush timed out");
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        await using var executor = _Executor(host, _TransactionalOptions(maxPreEntryFailures: 2));

        // when: the first two passes are handed back
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: no row was charged yet
        (await _RowsAsync(host)).Should().OnlyContain(static row => row.Retries == 0);
        rows.Should().OnlyContain(static row => row.PreEntryFailures == 2);

        // when: the fault is still there on the third pass
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: the attempt is charged, so the rows move toward their retry budget instead of running forever
        _runner.Passes.Should().Be(3);
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row => row.Retries == 1 && row.NextRetryAt != null && row.LockedUntil == null);

        // then: each pass counted one circuit failure and released every row's probe exactly once
        await _circuit
            .Received(3)
            .ReportFailureAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<Exception>(), Arg.Any<CancellationToken>());
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 3);
        _ReportedOutcomes().Should().Be(3);
    }

    [Fact]
    public async Task should_write_nothing_and_release_every_probe_when_the_commit_outcome_is_unknown()
    {
        // given: the commit failed and neither the probe nor the rollback could tell whether it landed
        _runner.FaultAfterHandler = static _ => new IndeterminateInboxCommitException(
            Guid.Empty,
            new TimeoutException("the commit reply was lost"),
            new TimeoutException("the rollback timed out")
        );
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        await using var executor = _Executor(host, _TransactionalOptions());

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: no outcome or release is written, so recovery settles the rows once their leases end
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryStates).Should().Be(0);
        host.Storage.CallsFinished(StorageOperation.ReleaseReceiveLeases).Should().Be(0);
        (await _RowsAsync(host)).Should().OnlyContain(static row => row.Retries == 0 && row.LockedUntil != null);
        foreach (var row in rows)
        {
            _circuit.Received(1).ReleaseHalfOpenProbe(Arg.Any<string>(), row.ProbeEpoch);
        }

        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().Be(0);
    }

    [Fact]
    public async Task should_charge_a_transactional_batch_with_backoff_when_the_commit_rolls_back_with_a_non_transient_fault()
    {
        // given: the commit fails with a definite non-transient rollback (UncommittedInboxCommitException)
        var commitFault = new InvalidOperationException("deferred constraint violation");
        _runner.FaultAfterHandler = _ => new UncommittedInboxCommitException(Guid.Empty, commitFault);
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        var startedAt = host.Clock.GetUtcNow();
        await using var executor = _Executor(host, _TransactionalOptions());

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: every row is charged once with delayed-retry backoff and no active lease (not zero-backoff abandoned)
        host.Storage.CallsFinished(StorageOperation.ReleaseReceiveLeases).Should().Be(0);
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(row =>
                row.Retries == 1
                && row.LockedUntil == null
                && row.NextRetryAt != null
                && row.NextRetryAt.Value > startedAt
            );
        rows.Should().OnlyContain(static row => row.ExceptionInfo!.Contains("deferred constraint violation"));
        await _circuit
            .Received(1)
            .ReportFailureAsync(
                Arg.Any<string>(),
                rows[0].ProbeEpoch,
                Arg.Is<Exception>(ex => ReferenceEquals(ex, commitFault)),
                Arg.Any<CancellationToken>()
            );
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().Be(1);
    }

    [Fact]
    public async Task should_hand_back_a_transactional_batch_with_backoff_when_the_commit_rolls_back_with_a_transient_fault()
    {
        // given: the commit fails with a definite transient rollback (UncommittedInboxCommitException)
        var commitFault = new SimulatedStoreException("serialization failure at commit");
        _runner.FaultAfterHandler = _ => new UncommittedInboxCommitException(Guid.Empty, commitFault);
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        var startedAt = host.Clock.GetUtcNow();
        await using var executor = _Executor(host, _TransactionalOptions());

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: every row is handed back unspent with pre-entry backoff and no active lease, and circuit hears the failure
        host.Storage.CallsFinished(StorageOperation.ReleaseReceiveLeases).Should().Be(0);
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(row =>
                row.Retries == 0
                && row.LockedUntil == null
                && row.NextRetryAt != null
                && row.NextRetryAt.Value > startedAt
            );
        rows.Should().OnlyContain(static row => row.PreEntryFailures == 1);
        await _circuit
            .Received(1)
            .ReportFailureAsync(
                Arg.Any<string>(),
                rows[0].ProbeEpoch,
                Arg.Is<Exception>(ex => ReferenceEquals(ex, commitFault)),
                Arg.Any<CancellationToken>()
            );
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().Be(1);
    }

    [Fact]
    public async Task should_refuse_request_client_calls_from_inside_a_transactional_batch_consumer_and_restore_scope()
    {
        // given: a transactional batch consumer that calls IRequestClient while holding the inbox transaction
        await using var host = await _StartAsync(configureSetup: setup => setup.AddRequestReply());
        var client = host.Services.GetRequiredService<IRequestClient>();
        Exception? insideTransactionalBatch = null;
        _probe.Behavior = async (batch, attemptNumber, cancellationToken) =>
        {
            _ = attemptNumber;
            batch.UnitOfWork.Should().NotBeNull();
            try
            {
                _ = await client.RequestAsync<BatchExecutionOrder, BatchExecutionOrder>(
                    BatchExecutionOrder.Topic,
                    new BatchExecutionOrder("probe"),
                    new RequestOptions { Timeout = TimeSpan.FromSeconds(1) },
                    cancellationToken
                );
            }
            catch (Exception ex)
            {
                insideTransactionalBatch = ex;
            }
        };

        var rows = await _AdmitAsync(host, 2);
        await using var executor = _Executor(host, _TransactionalOptions());

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: the call inside the transactional batch was refused immediately, and the ambient scope was cleared
        insideTransactionalBatch
            .Should()
            .BeOfType<InvalidOperationException>()
            .Which.Message.Should()
            .Contain("transactional inbox unit");

        var afterAct = () =>
            client.RequestAsync<BatchExecutionOrder, BatchExecutionOrder>(
                BatchExecutionOrder.Topic,
                new BatchExecutionOrder("after"),
                new RequestOptions { Timeout = TimeSpan.FromSeconds(1) },
                AbortToken
            );
        await afterAct
            .Should()
            .ThrowAsync<RequestFaultedException>(
                "after the transactional batch completes, the transactional guard is cleared and the request leaves the host"
            );
    }

    [Fact]
    public async Task should_release_every_row_uncharged_when_the_host_stops_during_the_handler()
    {
        // given: the host starts stopping while the handler runs
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _probe.Behavior = (_, _, cancellationToken) =>
        {
            stopping.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        };
        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 3);
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), stopping.Token);

        // then: the attempt is no failure, and its rows are let go for the next host at once
        host.Storage.CallsFinished(StorageOperation.ChangeReceiveRetryStates).Should().Be(0);
        host.Storage.CallsFinished(StorageOperation.ReleaseReceiveLeases).Should().Be(1);
        (await _RowsAsync(host))
            .Should()
            .HaveCount(3)
            .And.OnlyContain(static row => row.Retries == 0 && row.LockedUntil == null);
        _probe.Terminal.Should().BeEmpty();
        _ReleasedProbes(rows).Should().OnlyContain(static count => count == 1);
        _ReportedOutcomes().Should().Be(0);
    }

    [Fact]
    public async Task should_take_one_rate_limit_permit_per_row_of_a_batch()
    {
        // given: a window of four permits that does not renew during the test
        await using var host = await _StartAsync(consumer =>
            consumer.RateLimit(ConsumerRateLimit.FixedWindow(4, TimeSpan.FromHours(1)))
        );
        var rows = await _AdmitAsync(host, 3);
        await using var executor = _Executor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: the batch of three spent three permits, leaving one
        _probe.Calls.Should().ContainSingle();
        var limiters = host.GetRequiredService<ConsumerRateLimiters>();
        limiters.TryAcquire(_Descriptor(host)).Should().BeTrue();
        limiters.TryAcquire(_Descriptor(host)).Should().BeFalse();
    }

    [Fact]
    public async Task should_report_every_row_of_a_waiting_batch_as_waiting_in_rate_limiters()
    {
        // given: a rate-limited batch consumer with one permit already spent, and a batch with two live rows and one
        // expired row
        await using var host = await _StartAsync(static consumer =>
            consumer.RateLimit(ConsumerRateLimit.FixedWindow(1, TimeSpan.FromHours(1)))
        );
        var descriptor = _Descriptor(host);
        var limiters = host.GetRequiredService<ConsumerRateLimiters>();
        limiters.TryAcquire(descriptor).Should().BeTrue();

        var rows = await _AdmitAsync(host, 3);
        rows[2].Origin.Headers[Headers.DeliverBy] = host
            .Clock.GetUtcNow()
            .AddSeconds(-1)
            .ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        await using var executor = _Executor(host);

        // when: the batch waits for permits
        var running = executor.ExecuteAsync(_Batch(host, rows), cts.Token).AsTask();
        running.IsCompleted.Should().BeFalse();

        try
        {
            // then: every row in the batch, expired included, is tracked as waiting while permits are missing
            foreach (var row in rows)
            {
                limiters.IsWaiting(row.StorageId).Should().BeTrue();
            }
        }
        finally
        {
            await cts.CancelAsync();
            await running.Invoking(static t => t).Should().ThrowAsync<OperationCanceledException>();
        }

        // and: every row leaves the waiting set once the wait ends
        foreach (var row in rows)
        {
            limiters.IsWaiting(row.StorageId).Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_defer_a_persisted_batch_retry_without_waiting_when_rate_limited_and_run_when_permit_is_available()
    {
        // given: a rate-limited batch consumer with one permit per 10 s (shorter than InitialDispatchGrace)
        var period = TimeSpan.FromSeconds(10);
        await using var host = await _StartAsync(consumer =>
            consumer.RateLimit(ConsumerRateLimit.FixedWindow(1, period))
        );
        var descriptor = _Descriptor(host);
        var limiters = host.GetRequiredService<ConsumerRateLimiters>();
        limiters.TryAcquire(descriptor).Should().BeTrue();

        var rows = await _AdmitAsync(host, 1);
        host.Advance(TimeSpan.FromMinutes(1));
        var claimed = await host.Storage.GetReceivedMessagesOfNeedRetryAsync(
            descriptor.Lane,
            filter: null,
            cancellationToken: AbortToken
        );
        var retryRow = claimed.Single(m => m.StorageId == rows[0].StorageId);
        var deferredAt = host.Clock.GetUtcNow();

        var executionState = new RetryExecutionState { DefersWhenThrottled = true };
        await using var executor = _Executor(host);
        await using var scope = host.Services.CreateAsyncScope();
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when: a persisted retry runs with no permit available
        var running = executor
            .ExecuteRetryAsync(retryRow, descriptor, scope.ServiceProvider, executionState, guard.Token)
            .AsTask();
        if (!running.IsCompleted)
        {
            await Task.Yield();
        }

        var completed = running.IsCompleted;
        if (!completed)
        {
            await guard.CancelAsync();
            await running.ConfigureAwait(
                ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing
            );
        }

        // then: it returned at once, put the row back unleased due after the period, spent no retry, and did not run
        completed.Should().BeTrue("a throttled persisted batch retry must defer immediately without waiting");
        await running;
        _probe.Calls.Should().BeEmpty();
        executionState.LeaseClearedByTransition.Should().BeTrue();
        host.Storage.CallsFinished(StorageOperation.DeferReceivedRetry).Should().Be(1);
        host.Storage.CallsFinished(StorageOperation.ReleaseReceiveLeases).Should().Be(0);
        var stored = _Row(await _RowsAsync(host), "m-1");
        stored.LockedUntil.Should().BeNull();
        stored.Retries.Should().Be(0);
        stored.NextRetryAt.Should().Be(deferredAt + period);
    }

    [Fact]
    public async Task should_run_a_persisted_batch_retry_when_a_rate_limit_permit_is_available()
    {
        // given: a rate-limited batch consumer with a permit available
        await using var host = await _StartAsync(static consumer =>
            consumer.RateLimit(ConsumerRateLimit.FixedWindow(1, TimeSpan.FromHours(1)))
        );
        var descriptor = _Descriptor(host);
        var rows = await _AdmitAsync(host, 1);
        host.Advance(TimeSpan.FromMinutes(1));
        var claimed = await host.Storage.GetReceivedMessagesOfNeedRetryAsync(
            descriptor.Lane,
            filter: null,
            cancellationToken: AbortToken
        );
        var retryRow = claimed.Single(m => m.StorageId == rows[0].StorageId);

        var executionState = new RetryExecutionState { DefersWhenThrottled = true };
        await using var executor = _Executor(host);
        await using var scope = host.Services.CreateAsyncScope();

        // when
        await executor.ExecuteRetryAsync(retryRow, descriptor, scope.ServiceProvider, executionState, AbortToken);

        // then: the handler ran and the row succeeded
        _probe.Calls.Should().ContainSingle().Which.Ids.Should().Equal("m-1");
        host.Storage.CallsFinished(StorageOperation.DeferReceivedRetry).Should().Be(0);
        _Row(await _RowsAsync(host), "m-1").StatusName.Should().Be(StatusName.Succeeded);
        executionState.LeaseClearedByTransition.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, StorageOperation.LeaseReceivesAndReserveAttempts)]
    [InlineData(true, StorageOperation.ReserveReceiveAttempts)]
    [InlineData(false, StorageOperation.ChangeReceiveRetryStates)]
    [InlineData(true, StorageOperation.ChangeReceiveRetryStates)]
    public async Task should_release_half_open_probe_and_active_leases_when_batch_store_call_throws(
        bool persistedRetry,
        StorageOperation failingOperation
    )
    {
        // given: a real circuit breaker in HalfOpen with its probe acquired
        await using var host = await _StartAsync(configureSetup: static setup =>
            setup.Options.CircuitBreaker.OpenDuration = TimeSpan.FromMilliseconds(1)
        );
        var descriptor = _Descriptor(host);
        var circuit = host.GetRequiredService<ICircuitBreakerStateManager>();
        var circuitKey = CircuitBreakerKeys.For(descriptor.Lane, descriptor.ResolvedConsumerIdentity);
        (await circuit.ForceOpenAsync(circuitKey, AbortToken)).Should().BeTrue();
        host.Advance(TimeSpan.FromMilliseconds(2));
        circuit.GetState(circuitKey).Should().Be(CircuitBreakerState.HalfOpen);

        var rows = await _AdmitAsync(host, 1);
        if (persistedRetry)
        {
            host.Advance(TimeSpan.FromMinutes(1));
            var claimed = await host.Storage.GetReceivedMessagesOfNeedRetryAsync(
                descriptor.Lane,
                filter: null,
                cancellationToken: AbortToken
            );
            rows[0] = claimed.Single(m => m.StorageId == rows[0].StorageId);
        }

        if (failingOperation == StorageOperation.ChangeReceiveRetryStates)
        {
            // Expire the row so _EndExpiredAsync issues a failure write directly from _RunAsync.
            rows[0].Origin.Headers[Headers.DeliverBy] = host
                .Clock.GetUtcNow()
                .AddSeconds(-1)
                .ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        rows[0].ProbeEpoch = circuit.TryAcquireHalfOpenProbe(circuitKey)!.Value;
        circuit.TryAcquireHalfOpenProbe(circuitKey).Should().BeNull();
        host.Faults.FailStore(failingOperation);

        await using var executor = _RealCircuitExecutor(host);
        var executionState = new RetryExecutionState();
        await using var scope = host.Services.CreateAsyncScope();

        // when
        if (persistedRetry)
        {
            await executor.ExecuteRetryAsync(rows[0], descriptor, scope.ServiceProvider, executionState, AbortToken);
        }
        else
        {
            await executor.ExecuteAsync(_Batch(host, rows), AbortToken);
        }

        // then: the half-open probe is available again and no active lease stays held in storage
        circuit.GetState(circuitKey).Should().Be(CircuitBreakerState.HalfOpen);
        circuit.TryAcquireHalfOpenProbe(circuitKey).Should().NotBeNull();
        _Row(await _RowsAsync(host), "m-1").LockedUntil.Should().BeNull();
        if (persistedRetry)
        {
            executionState.LeaseClearedByTransition.Should().BeTrue();
        }
    }

    [Fact]
    public async Task should_release_already_reserved_leases_and_probe_when_second_reserve_step_throws()
    {
        // given: one unleased row and one leased row; leasing the unleased row succeeds, then reserving the leased row
        // throws
        await using var host = await _StartAsync(configureSetup: static setup =>
            setup.Options.CircuitBreaker.OpenDuration = TimeSpan.FromMilliseconds(1)
        );
        var descriptor = _Descriptor(host);
        var circuit = host.GetRequiredService<ICircuitBreakerStateManager>();
        var circuitKey = CircuitBreakerKeys.For(descriptor.Lane, descriptor.ResolvedConsumerIdentity);
        (await circuit.ForceOpenAsync(circuitKey, AbortToken)).Should().BeTrue();
        host.Advance(TimeSpan.FromMilliseconds(2));

        var rows = await _AdmitAsync(host, 2);
        host.Advance(TimeSpan.FromMinutes(1));
        var claimed = await host.Storage.GetReceivedMessagesOfNeedRetryAsync(
            descriptor.Lane,
            filter: null,
            cancellationToken: AbortToken
        );
        rows[1] = claimed.Single(m => m.StorageId == rows[1].StorageId);
        // Release rows[0] from the pickup claim so rows[0] enters _ReserveAsync unleased while rows[1] enters leased.
        await host.Storage.ReleaseReceiveLeasesAsync(
            [claimed.Single(m => m.StorageId == rows[0].StorageId)],
            AbortToken
        );
        rows[0].ProbeEpoch = circuit.TryAcquireHalfOpenProbe(circuitKey)!.Value;
        rows[1].ProbeEpoch = 0;
        host.Faults.FailStore(StorageOperation.ReserveReceiveAttempts);

        await using var executor = _RealCircuitExecutor(host);

        // when
        await executor.ExecuteAsync(_Batch(host, rows), AbortToken);

        // then: both the newly leased row and the pre-leased row are released, and the probe is free
        circuit.GetState(circuitKey).Should().Be(CircuitBreakerState.HalfOpen);
        circuit.TryAcquireHalfOpenProbe(circuitKey).Should().NotBeNull();
        (await _RowsAsync(host)).Should().HaveCount(2).And.OnlyContain(static row => row.LockedUntil == null);
    }

    [Fact]
    public async Task should_release_half_open_probe_when_batch_is_canceled_while_waiting_for_rate_limit_permits()
    {
        // given: a rate-limited batch consumer whose single permit is already spent, and a HalfOpen probe waiting for
        // permits
        await using var host = await _StartAsync(
            tune: static consumer => consumer.RateLimit(ConsumerRateLimit.FixedWindow(1, TimeSpan.FromHours(1))),
            configureSetup: static setup => setup.Options.CircuitBreaker.OpenDuration = TimeSpan.FromMilliseconds(1)
        );
        var descriptor = _Descriptor(host);
        var limiters = host.GetRequiredService<ConsumerRateLimiters>();
        limiters.TryAcquire(descriptor).Should().BeTrue();

        var circuit = host.GetRequiredService<ICircuitBreakerStateManager>();
        var circuitKey = CircuitBreakerKeys.For(descriptor.Lane, descriptor.ResolvedConsumerIdentity);
        (await circuit.ForceOpenAsync(circuitKey, AbortToken)).Should().BeTrue();
        host.Advance(TimeSpan.FromMilliseconds(2));

        var rows = await _AdmitAsync(host, 2);
        rows[0].ProbeEpoch = circuit.TryAcquireHalfOpenProbe(circuitKey)!.Value;
        rows[1].ProbeEpoch = 0;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        await using var executor = _RealCircuitExecutor(host);

        // when: the batch blocks waiting for permits and is canceled
        var running = executor.ExecuteAsync(_Batch(host, rows), cts.Token).AsTask();
        running.IsCompleted.Should().BeFalse();
        await cts.CancelAsync();
        await running.Invoking(static t => t).Should().ThrowAsync<OperationCanceledException>();

        // then: the half-open probe is free again
        circuit.GetState(circuitKey).Should().Be(CircuitBreakerState.HalfOpen);
        circuit.TryAcquireHalfOpenProbe(circuitKey).Should().NotBeNull();
    }

    [Fact]
    public async Task should_stop_lease_renewal_before_catch_filters_when_durable_batch_handler_throws()
    {
        // given: a renewal tick is in flight and will report Lost when released; the durable batch handler throws
        // while that renewal is still in flight
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Synchronous continuation: throwing inside the handler immediately reaches either StopAsync (fixed) or the
        // catch handler's state write (unfixed) before the next line releases the in-flight renewal.
        var throwFromHandler = new TaskCompletionSource();
        var renewalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRenewal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewalEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stateWriteWhileRenewalRunning = false;

        await using var host = await _StartAsync();
        var rows = await _AdmitAsync(host, 2);

        var innerStorage = host.GetRequiredService<IDataStorage>();
        var gateStorage = Substitute.For<IDataStorage>();
        gateStorage
            .LeaseReceivesAndReserveAttemptsAsync(
                Arg.Any<IReadOnlyList<MediumMessage>>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                innerStorage.LeaseReceivesAndReserveAttemptsAsync(
                    call.ArgAt<IReadOnlyList<MediumMessage>>(0),
                    call.ArgAt<TimeSpan>(1),
                    call.ArgAt<CancellationToken>(2)
                )
            );
        gateStorage
            .RenewReceiveLeasesAsync(
                Arg.Any<IReadOnlyList<MediumMessage>>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => new ValueTask<IReadOnlyList<ReceivedRowResult>>(renewAsync(call)));

        async Task<IReadOnlyList<ReceivedRowResult>> renewAsync(NSubstitute.Core.CallInfo call)
        {
            var targets = call.ArgAt<IReadOnlyList<MediumMessage>>(0);
            renewalStarted.TrySetResult();
            await releaseRenewal.Task.WaitAsync(AbortToken);
            renewalEnded.TrySetResult();

            return targets
                .Select(static row => new ReceivedRowResult
                {
                    StorageId = row.StorageId,
                    Outcome = ReceivedRowOutcome.Stale,
                })
                .ToArray();
        }

        gateStorage
            .ChangeReceiveRetryStatesAsync(
                Arg.Any<IReadOnlyList<ReceiveRetryStateChange>>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                if (!renewalEnded.Task.IsCompleted)
                {
                    stateWriteWhileRenewalRunning = true;
                }

                return innerStorage.ChangeReceiveRetryStatesAsync(
                    call.ArgAt<IReadOnlyList<ReceiveRetryStateChange>>(0),
                    call.ArgAt<DbTransaction?>(1),
                    call.ArgAt<CancellationToken>(2)
                );
            });
        gateStorage
            .ReleaseReceiveLeasesAsync(Arg.Any<IReadOnlyList<MediumMessage>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                innerStorage.ReleaseReceiveLeasesAsync(
                    call.ArgAt<IReadOnlyList<MediumMessage>>(0),
                    call.ArgAt<CancellationToken>(1)
                )
            );

        var renewalInterval = host.GetRequiredService<IOptions<MessagingOptions>>()
            .Value.RetryPolicy.ResolveLeaseRenewalInterval();

        _probe.Behavior = async (_, _, _) =>
        {
            handlerEntered.TrySetResult();
            await throwFromHandler.Task;
            throw new InvalidOperationException("handler boom");
        };

        await using var executor = ActivatorUtilities.CreateInstance<BatchSubscribeExecutor>(
            host.Services,
            gateStorage,
            host.GetRequiredService<IOptions<MessagingOptions>>(),
            _circuit
        );

        // when
        var mark = host.Clock.WaitMark;
        var execution = executor.ExecuteAsync(_Batch(host, rows), AbortToken).AsTask();
        await handlerEntered.Task.WaitAsync(AbortToken);
        await host.WhenWaitArmedAsync(mark, due => due > TimeSpan.Zero && due <= renewalInterval, AbortToken);
        host.Advance(renewalInterval);
        await renewalStarted.Task.WaitAsync(AbortToken);

        throwFromHandler.TrySetResult();
        releaseRenewal.TrySetResult();
        await execution.WaitAsync(AbortToken);

        // then: renewal stopped before catch filters evaluated, IsLost was observed, and no failure state was written
        stateWriteWhileRenewalRunning.Should().BeFalse();
        await gateStorage
            .DidNotReceive()
            .ChangeReceiveRetryStatesAsync(
                Arg.Any<IReadOnlyList<ReceiveRetryStateChange>>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<CancellationToken>()
            );
        await gateStorage
            .Received(1)
            .ReleaseReceiveLeasesAsync(Arg.Any<IReadOnlyList<MediumMessage>>(), Arg.Any<CancellationToken>());
    }

    private Task<SimulationHost> _StartAsync(
        Action<ConsumerTuningBuilder>? tune = null,
        Action<MessagingSetupBuilder>? configureSetup = null
    )
    {
        return SimulationHost.StartAsync(
            setup =>
            {
                _Configure(setup, _probe, tune);
                PipelineHosts.QuietRetryPickup(setup);
                configureSetup?.Invoke(setup);
            },
            services => _ConfigureServices(services, _probe),
            broker: null,
            AbortToken
        );
    }

    // A second host on the first one's store, whose retry pickup runs and whose handler calls its own probe records.
    private Task<SimulationHost> _StartBesideAsync(SimulationHost running, BatchExecutionProbe probe)
    {
        return SimulationHost.StartBesideAsync(
            running,
            setup =>
            {
                _Configure(setup, probe, tune: null);
                setup.Options.RetryProcessor.AdaptivePolling = false;
                setup.Options.RetryProcessor.BaseInterval = PipelineHosts.PollInterval;
            },
            services => _ConfigureServices(services, probe),
            AbortToken
        );
    }

    private static void _Configure(
        MessagingSetupBuilder setup,
        BatchExecutionProbe probe,
        Action<ConsumerTuningBuilder>? tune
    )
    {
        setup.AddModule<BatchExecutionModule>();
        setup.Options.RetryPolicy.OnTerminal = probe.RecordTerminalAsync;
        setup.Options.RetryPolicy.DispatchTimeout = _DispatchTimeout;
        setup.Tune(BatchExecutionConsumer.Identity, consumer =>
        {
            consumer
                .Batch(10, TimeSpan.FromSeconds(2))
                .FailurePolicy(policy => policy.Delayed(1, _RetryDelay, _RetryDelay));
            tune?.Invoke(consumer);
        });
    }

    private void _ConfigureServices(IServiceCollection services, BatchExecutionProbe probe)
    {
        services.AddSingleton(probe);
        services.AddSingleton<IMessageStateObserver>(_states);
        services.AddSingleton<IInboxTransactionRunner>(_runner);
        services.ConfigureMessaging(messaging => messaging.Message(BatchExecutionOrder.Topic, MessageLanes.Queue));
    }

    /// <summary>
    /// Runs a batch of three whose handler fails m-2 on <paramref name="host"/>, and returns once the host is inside
    /// the failure write with the success write already stored. The write never reaches the store in the time a test
    /// takes to recover, and the attempt's lease renewal has ended by then, so what is stored is what a host that dies
    /// at that point leaves. The returned attempt ends only once the clock passes <see cref="_StuckWrite"/>.
    /// </summary>
    private async Task<StuckExecution> _DieBetweenTheWritesAsync(SimulationHost host, BatchSubscribeExecutor executor)
    {
        _probe.Behavior = static (batch, _, _) =>
        {
            batch.Fail(batch.Messages[1], new TimeoutException("dependency timed out"));
            return ValueTask.CompletedTask;
        };
        var rows = await _AdmitAsync(host, 3);
        host.Faults.DelayStoreCommit(StorageOperation.ChangeReceiveRetryStates, _StuckWrite, onCall: 2);
        var mark = host.Clock.WaitMark;

        var attempt = executor.ExecuteAsync(_Batch(host, rows), AbortToken).AsTask();
        await host.WhenWaitArmedAsync(mark, static due => due == _StuckWrite, AbortToken);

        var stored = await _RowsAsync(host);
        _Row(stored, "m-1").StatusName.Should().Be(StatusName.Succeeded);
        _Row(stored, "m-3").StatusName.Should().Be(StatusName.Succeeded);
        var orphan = _Row(stored, "m-2");
        orphan.StatusName.Should().Be(StatusName.Scheduled);
        orphan.Retries.Should().Be(0);
        orphan.LockedUntil.Should().Be(host.Clock.GetUtcNow() + _DispatchTimeout);

        return new StuckExecution(host, attempt);
    }

    // The executor under test, apart from the host's own: it reports to the recording circuit, and it may run on the
    // transactional tier, which the simulated store cannot take part in, through the scripted runner.
    private BatchSubscribeExecutor _Executor(SimulationHost host, MessagingOptions? options = null)
    {
        var resolved = options is null
            ? host.GetRequiredService<IOptions<MessagingOptions>>()
            : Options.Create(options);

        return ActivatorUtilities.CreateInstance<BatchSubscribeExecutor>(host.Services, resolved, _circuit);
    }

    private static BatchSubscribeExecutor _RealCircuitExecutor(SimulationHost host)
    {
        return ActivatorUtilities.CreateInstance<BatchSubscribeExecutor>(host.Services);
    }

    private MessagingOptions _TransactionalOptions(int maxPreEntryFailures = 10)
    {
        var options = new MessagingOptions { MinimumInboxGuarantee = InboxGuarantee.Transactional };
        options.RetryPolicy.MaxPreEntryFailures = maxPreEntryFailures;
        options.RetryPolicy.OnTerminal = _probe.RecordTerminalAsync;
        return options;
    }

    private static ClosedConsumeBatch _Batch(SimulationHost host, List<MediumMessage> rows) =>
        new(_Descriptor(host), rows, TenantId: null, ConsumeBatchCompletion.Size);

    // How many times each row's half-open probe was released by the executor.
    private List<int> _ReleasedProbes(List<MediumMessage> rows)
    {
        var released = _circuit
            .ReceivedCalls()
            .Where(static call =>
                string.Equals(
                    call.GetMethodInfo().Name,
                    nameof(ICircuitBreakerStateManager.ReleaseHalfOpenProbe),
                    StringComparison.Ordinal
                )
            )
            .Select(static call => (long)call.GetArguments()[1]!)
            .ToList();

        return rows.ConvertAll(row => released.Count(epoch => epoch == row.ProbeEpoch));
    }

    // How many success or failure outcomes the executor reported to the circuit.
    private int _ReportedOutcomes() =>
        _circuit
            .ReceivedCalls()
            .Count(static call =>
                call.GetMethodInfo().Name
                    is nameof(ICircuitBreakerStateManager.ReportFailureAsync)
                        or nameof(ICircuitBreakerStateManager.ReportSuccessAsync)
            );

    private static ConsumerExecutorDescriptor _Descriptor(SimulationHost host) =>
        host.GetRequiredService<MethodMatcherCache>()
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(static descriptors => descriptors)
            .Single(static descriptor =>
                string.Equals(descriptor.ConsumerIdentity, BatchExecutionConsumer.Identity, StringComparison.Ordinal)
            );

    // Rows stored before the handover, each with a probe epoch of its own so the circuit's calls tell them apart.
    private static async Task<List<MediumMessage>> _AdmitAsync(SimulationHost host, int count)
    {
        var descriptor = _Descriptor(host);
        var rows = new List<MediumMessage>(count);
        for (var i = 1; i <= count; i++)
        {
            var id = $"m-{i}";
            var origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = id,
                    [Headers.MessageName] = descriptor.MessageName,
                    [Headers.ConsumerIdentity] = descriptor.ConsumerIdentity,
                },
                new BatchExecutionOrder(id)
            );
            var admitted = await host.Storage.AdmitReceivedMessageAsync(
                descriptor.MessageName,
                descriptor.ConsumerIdentity!,
                descriptor.MessageContractVersion!,
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = origin,
                    Content = string.Empty,
                    Lane = descriptor.Lane,
                },
                cancellationToken: AbortToken
            );

            admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
            admitted.Message.ProbeEpoch = i;
            rows.Add(admitted.Message);
        }

        return rows;
    }

    private static MessageView _Row(IReadOnlyList<MessageView> rows, string id) =>
        rows.Single(row => string.Equals(row.MessageId, id, StringComparison.Ordinal));

    private static async Task<IReadOnlyList<MessageView>> _RowsAsync(SimulationHost host)
    {
        var page = await host
            .Storage.GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = BatchExecutionOrder.Name,
                    CurrentPage = 0,
                    PageSize = 100,
                },
                AbortToken
            );

        return page.Items;
    }

    /// <summary>An execution still inside a write; a test that fails before it lets the write end ends it here.</summary>
    private sealed class StuckExecution(SimulationHost host, Task attempt) : IAsyncDisposable
    {
        public Task Attempt { get; } = attempt;

        public async ValueTask DisposeAsync()
        {
            if (!Attempt.IsCompleted)
            {
                host.Advance(_StuckWrite);
            }

            // The test awaits the attempt for its outcome; this only keeps it from outliving the host's services.
            await Attempt.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Every received-row state write that landed, in the order the executor reported them.</summary>
    private sealed class StateWrites : IMessageStateObserver
    {
        private readonly ConcurrentQueue<(Guid StorageId, StatusName? Status)> _writes = new();

        public IReadOnlyList<(Guid StorageId, StatusName? Status)> All => [.. _writes];

        public IReadOnlyList<StatusName?> Of(MediumMessage row) =>
            [.. _writes.Where(write => write.StorageId == row.StorageId).Select(static write => write.Status)];

        public void OnStateWritten(
            MessageType messageType,
            MediumMessage message,
            StatusName? status = null,
            bool isTerminal = false
        )
        {
            if (messageType == MessageType.Subscribe)
            {
                _writes.Enqueue((message.StorageId, status));
            }
        }
    }

    /// <summary>
    /// A transactional inbox runner that runs the handler and then fails the attempt the way the test scripts, as a
    /// relational runner does when the handler's own writes fail to flush or the commit fails: nothing commits.
    /// </summary>
    private sealed class ScriptedInboxTransactionRunner : IInboxTransactionRunner
    {
        private int _passes;

        /// <summary>The fault an attempt fails with after its handler returned, given the attempt's number from one.</summary>
        public Func<int, Exception> FaultAfterHandler { get; set; } =
            static _ => new InvalidOperationException("The test scripted no fault for the attempt.");

        public int Passes => Volatile.Read(ref _passes);

        public Task ExecuteAsync(
            MediumMessage message,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        )
        {
            throw new NotSupportedException("Batch settlement tests run batches only.");
        }

        public Task RehearseAsync(
            Guid storageId,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("These tests run without a host environment, so nothing is rehearsed.");

        public async Task ExecuteBatchAsync(
            IReadOnlyList<MediumMessage> messages,
            Func<IUnitOfWork, CancellationToken, Task<InboxBatchSettlement>> handler,
            CancellationToken cancellationToken
        )
        {
            var pass = Interlocked.Increment(ref _passes);
            await handler(Substitute.For<IUnitOfWork>(), cancellationToken);
            throw FaultAfterHandler(pass);
        }
    }
}
