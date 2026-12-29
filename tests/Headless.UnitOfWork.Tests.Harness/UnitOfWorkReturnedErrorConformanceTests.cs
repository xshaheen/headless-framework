// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>
/// What a block that returns a failed <see cref="Result" /> or <see cref="Result{T}" /> leaves behind, asserted
/// identically for every <c>RunAsync</c> spelling: nothing. An owned block rolls back and hands its error to the caller
/// without a replay. A joined block marks its owner's unit rollback-only, and the owner rolls back whether it passes the
/// error on or reports success.
/// </summary>
public abstract class UnitOfWorkReturnedErrorConformanceTests(IUnitOfWorkReplayFixture fixture) : TestBase
{
    private static readonly Error _Refused = new ConflictError("test:refused", "The joined block refused.");
    private static readonly Error _OwnerRefused = new ConflictError("test:owner_refused", "The owner refused.");

    [Fact]
    public virtual async Task should_roll_back_and_return_the_error_once_when_an_owned_block_returns_a_failed_result()
    {
        await fixture.ResetAsync(AbortToken);
        var probe = new UnitProbe();

        var result = await fixture.RunAsync<Result<int>>(
            async (context, ct) =>
            {
                probe.Observe(context.UnitOfWork);
                await context.InsertProbeRowAsync("refused", ct);

                return _Refused;
            },
            AbortToken
        );

        result.TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(_Refused);
        probe.Attempts.Should().Be(1, "a returned error is an answer, so nothing replays it");
        probe.Completions.Should().Be(0);
        probe.Failures.Should().ContainSingle().Which.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        probe.Failures[0].Exception.Should().BeNull("the block returned; nothing was thrown");
        probe.Unit!.State.Should().Be(UnitOfWorkState.Failed);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_roll_back_when_an_owned_block_returns_a_failed_result_without_a_value()
    {
        await fixture.ResetAsync(AbortToken);

        var result = await fixture.RunAsync<Result>(
            async (context, ct) =>
            {
                await context.InsertProbeRowAsync("refused", ct);

                return _Refused;
            },
            AbortToken
        );

        result.TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(_Refused);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_commit_when_an_owned_block_returns_a_successful_result()
    {
        await fixture.ResetAsync(AbortToken);
        var probe = new UnitProbe();

        var result = await fixture.RunAsync<Result<int>>(
            async (context, ct) =>
            {
                probe.Observe(context.UnitOfWork);
                await context.InsertProbeRowAsync("accepted", ct);

                return 42;
            },
            AbortToken
        );

        result.Should().Be((Result<int>)42);
        probe.Attempts.Should().Be(1);
        probe.Completions.Should().Be(1);
        probe.Failures.Should().BeEmpty();
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_commit_when_a_joined_block_and_its_owner_both_succeed()
    {
        await fixture.ResetAsync(AbortToken);
        Error? mark = _Refused;

        var result = await fixture.RunAsync<Result>(
            async (context, ct) =>
            {
                _ = await context.RunJoinedAsync<Result>(
                    async (_, joinedCt) =>
                    {
                        await context.InsertProbeRowAsync("joined", joinedCt);

                        return Result.Success;
                    },
                    ct
                );
                mark = context.UnitOfWork.RollbackOnlyError;

                return Result.Success;
            },
            AbortToken
        );

        result.IsSuccess.Should().BeTrue();
        mark.Should().BeNull();
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_return_the_owners_error_when_the_owner_passes_a_joined_failure_on()
    {
        await fixture.ResetAsync(AbortToken);
        var probe = new UnitProbe();

        var result = await fixture.RunAsync<Result<int>>(
            async (context, ct) =>
            {
                probe.Observe(context.UnitOfWork);
                await context.InsertProbeRowAsync("owner", ct);
                var joined = await _RunRefusedJoinAsync(context, ct);
                joined.IsSuccess.Should().BeFalse("the joined caller receives its own error");

                return _OwnerRefused;
            },
            AbortToken
        );

        result.TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(_OwnerRefused, "the owner decides what its caller sees");
        probe.Attempts.Should().Be(1);
        probe.Completions.Should().Be(0);
        probe.Failures.Should().ContainSingle().Which.Exception.Should().BeNull();
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_roll_back_and_throw_the_joined_error_when_the_owner_reports_success()
    {
        await fixture.ResetAsync(AbortToken);
        var probe = new UnitProbe();
        Error? mark = null;

        var act = () =>
            fixture.RunAsync<Result<int>>(
                async (context, ct) =>
                {
                    probe.Observe(context.UnitOfWork);
                    await context.InsertProbeRowAsync("owner", ct);
                    _ = await _RunRefusedJoinAsync(context, ct);
                    mark = context.UnitOfWork.RollbackOnlyError;

                    return 1;
                },
                AbortToken
            );

        var thrown = (await act.Should().ThrowAsync<UnitOfWorkRollbackOnlyException>()).Which;
        thrown.Error.Should().BeSameAs(_Refused);
        thrown.Message.Should().Contain("test:refused");
        mark.Should().BeSameAs(_Refused, "the owner can read the mark before it returns");
        probe.Attempts.Should().Be(1, "a replay would reach the same refusal");
        probe.Completions.Should().Be(0);
        var failure = probe.Failures.Should().ContainSingle().Which;
        failure.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        failure.Exception.Should().BeSameAs(thrown);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_report_the_first_joined_error_when_several_joined_blocks_fail()
    {
        await fixture.ResetAsync(AbortToken);

        var act = () =>
            fixture.RunAsync(
                async (context, ct) =>
                {
                    _ = await _RunRefusedJoinAsync(context, ct);
                    _ = await context.RunJoinedAsync<Result>((_, _) => Task.FromResult<Result>(_OwnerRefused), ct);

                    return 1;
                },
                AbortToken
            );

        (await act.Should().ThrowAsync<UnitOfWorkRollbackOnlyException>()).Which.Error.Should().BeSameAs(_Refused);
    }

    [Fact]
    public virtual async Task should_start_a_replay_unmarked_when_the_owner_faults_after_a_joined_failure()
    {
        await fixture.ResetAsync(AbortToken);
        var attempts = 0;

        var act = () =>
            fixture.RunAsync(
                async (context, ct) =>
                {
                    attempts++;

                    if (attempts == 1)
                    {
                        _ = await _RunRefusedJoinAsync(context, ct);

                        throw new ReplayableFaultException();
                    }

                    await context.InsertProbeRowAsync("replayed", ct);

                    return attempts;
                },
                AbortToken
            );

        if (fixture.ReplaysBeforeCommit)
        {
            (await act()).Should().Be(2, "the mark belongs to the attempt's unit, and the replay has its own");
        }
        else
        {
            await act.Should().ThrowAsync<ReplayableFaultException>("the owner's own fault wins over the mark");
        }

        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(fixture.ReplaysBeforeCommit ? 1 : 0);
    }

    [Fact]
    public virtual async Task should_throw_and_roll_back_when_the_block_returns_an_unassigned_result()
    {
        await fixture.ResetAsync(AbortToken);

        var act = () =>
            fixture.RunAsync<Result<int>>(
                async (context, ct) =>
                {
                    await context.InsertProbeRowAsync("unassigned", ct);

                    return default;
                },
                AbortToken
            );

        await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_keep_the_committed_rows_when_the_block_completed_its_unit_before_it_failed()
    {
        await fixture.ResetAsync(AbortToken);
        var attempts = 0;

        var result = await fixture.RunAsync<Result<int>>(
            async (context, ct) =>
            {
                attempts++;
                await context.InsertProbeRowAsync("committed", ct);
                await context.UnitOfWork.CompleteAsync(ct);

                return _Refused;
            },
            AbortToken
        );

        result.IsSuccess.Should().BeFalse();
        attempts.Should().Be(1);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1, "a commit the block made itself stands");
    }

    private static Task<Result<int>> _RunRefusedJoinAsync(IUnitOfWorkReplayContext context, CancellationToken ct)
    {
        return context.RunJoinedAsync<Result<int>>(
            async (_, joinedCt) =>
            {
                await context.InsertProbeRowAsync("joined", joinedCt);

                return _Refused;
            },
            ct
        );
    }

    private sealed class UnitProbe
    {
        public int Attempts { get; private set; }

        public int Completions { get; private set; }

        public List<UnitOfWorkFailure> Failures { get; } = [];

        public IUnitOfWork? Unit { get; private set; }

        public void Observe(IUnitOfWork unit)
        {
            Attempts++;
            Unit = unit;
            unit.OnCompleted(() =>
            {
                Completions++;

                return ValueTask.CompletedTask;
            });
            unit.OnFailed(failure =>
            {
                Failures.Add(failure);

                return ValueTask.CompletedTask;
            });
        }
    }
}
