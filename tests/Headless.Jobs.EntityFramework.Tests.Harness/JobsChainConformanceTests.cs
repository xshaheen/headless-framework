// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.EntityFramework.Testing;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Jobs.Internal;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Provider-neutral conformance for typed <see cref="JobWorkflow"/> runtime semantics on every relational backend
/// (Postgres, SQL Server). Proves the storage-visible behaviors the native SQL introduced for deep claim/hydration
/// via recursive CTEs and the timed-descendant claim gate plus the set-based release/skip reconcile, plus the
/// atomic-persistence contract for the whole tree.
/// <para>
/// These scenarios drive the <b>public</b> provider surface (<see cref="IJobPersistenceProvider" />
/// claim/reconcile members and <see cref="IJobScheduler.EnqueueAsync(JobWorkflow,System.Threading.CancellationToken)" />)
/// and assert the resulting durable row transitions — the same "storage-visible transitions are the contract" style as
/// <see cref="JobsCoordinationConformanceTests{TFixture}" /> and <see cref="JobsClaimConformanceTests{TFixture}" />. The
/// in-process executor recursion and the non-timed run/skip cascade are provider-agnostic C# (the executor is internal)
/// and are proven in-memory by the unit suite; this harness's job is the provider SQL those decisions rest on. A parent's
/// terminal state is simulated with a fenced <c>UpdateTimeJobAsync</c> completion (exactly what the executor issues),
/// then the real provider reconcile is invoked and the durable outcome asserted.
/// </para>
/// Each leaf derives a sealed class with <c>[Collection&lt;TFixture&gt;]</c> and re-declares the methods with
/// <c>[Fact]</c> so the runner discovers them per provider.
/// </summary>
public abstract class JobsChainConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _RunConditionMismatchReason = "Rule RunCondition did not match!";

    // Persistence half. A conditional tree flattens onto ParentId/RunCondition rows: Then -> OnSuccess,
    // Catch -> OnFailure, every node persisted atomically, and per-node validation reaches beyond the root.
    [Fact]
    public virtual async Task enqueue_persists_conditional_tree_edges()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-persist", ct);

        // charge.Then(receipt); charge.Catch(refund); refund.Then(notify) — both edge kinds, depth 3 on the catch arm.
        var builder = JobWorkflow.Start(_Payload("charge"), scheduledAt: FixedInstants.FarFuture);
        builder.Root.Then(_Payload("receipt"));
        var refund = builder.Root.Catch(_Payload("refund"));
        refund.Then(_Payload("notify"));

        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

        var root = await _ReadNodeAsync(rootId, ct);
        root.Status.Should().Be(JobStatus.Idle);
        root.ParentId.Should().BeNull();
        root.RunCondition.Should().BeNull("the root carries no run condition");

        var rootChildren = await _ChildrenAsync(rootId, ct);
        rootChildren.Should().HaveCount(2);
        var receiptId = rootChildren.Single(c => c.Condition == RunCondition.OnSuccess).Id;
        var refundId = rootChildren.Single(c => c.Condition == RunCondition.OnFailure).Id;

        (await _ReadNodeAsync(receiptId, ct)).RunCondition.Should().Be(RunCondition.OnSuccess);
        var refundRow = await _ReadNodeAsync(refundId, ct);
        refundRow.RunCondition.Should().Be(RunCondition.OnFailure);
        refundRow.ParentId.Should().Be(rootId);

        var refundChildren = await _ChildrenAsync(refundId, ct);
        refundChildren.Should().ContainSingle();
        refundChildren[0].Condition.Should().Be(RunCondition.OnSuccess);
        (await _ReadNodeAsync(refundChildren[0].Id, ct)).Status.Should().Be(JobStatus.Idle);

        // 4 workflow step rows + 1 hidden completion row.
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(5);
    }

    // The Parent/Children FK is DeleteBehavior.NoAction on every relational provider, so deleting a chain root has to
    // remove the subtree explicitly — nothing cascades. Four levels, because the previous implementation reached two.
    // Built as a raw time-job tree (workflows are frozen and cannot be deleted while running).
    [Fact]
    public virtual async Task deleting_a_chain_root_removes_every_descendant_row()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-delete", ct);

        var n1 = _NewRawNode("n1", FixedInstants.FarFuture);
        var n2 = _AddRawChild(n1, "n2", RunCondition.OnSuccess);
        var n3 = _AddRawChild(n2, "n3", RunCondition.OnSuccess);
        _AddRawChild(n3, "n4", RunCondition.OnSuccess);
        _AddRawChild(n2, "n2-catch", RunCondition.OnFailure);

        var rootId = await _AddRawTreeAsync(host, n1, ct);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(5);

        (await host.Persistence.RemoveTimeJobsAsync([rootId], ct)).Should().Be(5);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
    }

    // An append that commits after discovery invalidates the first delete attempt through the NoAction FK. The retry
    // must discard that attempt, rediscover the new depth-three row, and report only the committed count. The conflict
    // back-off waits real time, so a host whose app clock is faked and never advanced must still finish the retry.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task deleting_a_chain_retries_when_append_commits_after_discovery(bool useFakeAppClock)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "chain-delete-append",
            timeProvider: useFakeAppClock ? new FakeTimeProvider(FixedInstants.LongPast) : null,
            cancellationToken: ct
        );
        var root = _NewRawNode("append-root", FixedInstants.FarFuture);
        var child = _AddRawChild(root, "append-child", RunCondition.OnSuccess);
        var grandchild = _AddRawChild(child, "append-grandchild", RunCondition.OnSuccess);
        _AddRawChild(grandchild, "append-great-grandchild", RunCondition.OnSuccess);
        _AddRawChild(child, "append-catch", RunCondition.OnFailure);

        var rootId = await _AddRawTreeAsync(host, root, ct);
        var firstLevelChildId = (await _ChildrenAsync(rootId, ct)).Single().Id;
        // Attempt history cascades from each run, so it adds no conflict of its own and is deleted with its members.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
            db.Set<TimeJobAttemptEntity>()
                .AddRange(
                    new TimeJobAttemptEntity
                    {
                        RunId = rootId,
                        Number = 1,
                        Outcome = JobAttemptOutcome.Failed,
                    },
                    new TimeJobAttemptEntity
                    {
                        RunId = firstLevelChildId,
                        Number = 1,
                        Outcome = JobAttemptOutcome.Failed,
                    }
                );
            await db.SaveChangesAsync(ct);
        }

        var (deleted, seamCalls) = await _DeleteWithConcurrentAppendAsync(
            host,
            rootId,
            firstLevelChildId,
            "appended-after-discovery",
            [rootId],
            ct,
            timeout: TimeSpan.FromSeconds(30)
        );

        deleted.Should().Be(6);
        seamCalls.Should().Be(2, "the committed append must force one fresh-discovery retry");
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
        (await host.Persistence.GetTimeJobAttemptsAsync(rootId, ct)).Should().BeEmpty();
        (await host.Persistence.GetTimeJobAttemptsAsync(firstLevelChildId, ct)).Should().BeEmpty();
    }

    // Once the delete commits, a stale graph cannot recreate a child whose parent no longer exists.
    [Fact]
    public virtual async Task appending_to_a_chain_after_delete_fails_without_creating_a_row()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-append-after-delete", ct);
        var root = _NewRawNode("stale-root", FixedInstants.FarFuture);
        var child = _AddRawChild(root, "stale-child", RunCondition.OnSuccess);
        _AddRawChild(child, "stale-grandchild", RunCondition.OnSuccess);

        var rootId = await _AddRawTreeAsync(host, root, ct);
        var staleRoot = await host.Persistence.GetTimeJobByIdAsync(rootId, ct);
        staleRoot.Should().NotBeNull();
        staleRoot!.Children.Add(_NewAppendedChild("stale-append"));

        (await host.Persistence.RemoveTimeJobsAsync([rootId], ct)).Should().Be(3);
        var update = await host.TimeJobs.UpdateAsync(staleRoot, ct);

        update.IsSucceeded.Should().BeFalse("the deleted parent cannot satisfy the child's foreign key");
        update.Exception.Should().NotBeNull();
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
    }

    // A conflict in one tree retries the whole batch, so the committed attempt counts both complete trees once.
    [Fact]
    public virtual async Task batch_chain_delete_retries_with_fresh_discovery_and_returns_exact_count()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-delete-batch-append", ct);
        var firstRoot = _NewRawNode("batch-first-root", FixedInstants.FarFuture);
        _AddRawChild(
            _AddRawChild(firstRoot, "batch-first-child", RunCondition.OnSuccess),
            "batch-first-grandchild",
            RunCondition.OnSuccess
        );
        var secondRoot = _NewRawNode("batch-second-root", FixedInstants.FarFuture);
        _AddRawChild(
            _AddRawChild(secondRoot, "batch-second-child", RunCondition.OnSuccess),
            "batch-second-grandchild",
            RunCondition.OnSuccess
        );

        var firstRootId = await _AddRawTreeAsync(host, firstRoot, ct);
        var secondRootId = await _AddRawTreeAsync(host, secondRoot, ct);
        var secondFirstLevelChildId = (await _ChildrenAsync(secondRootId, ct)).Single().Id;

        var (deleted, seamCalls) = await _DeleteWithConcurrentAppendAsync(
            host,
            secondRootId,
            secondFirstLevelChildId,
            "batch-appended-after-discovery",
            [firstRootId, secondRootId],
            ct
        );

        deleted.Should().Be(7);
        seamCalls.Should().Be(2, "the batch must retry as one fresh transaction");
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
    }

    // The level-one variant guards the frontier boundary: a child added directly under the root after discovery must
    // also invalidate the first attempt and be included by the retry.
    [Fact]
    public virtual async Task deleting_a_chain_retries_when_child_is_appended_directly_to_root()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-delete-root-append", ct);
        var root = _NewRawNode("root-append-root", FixedInstants.FarFuture);
        var child = _AddRawChild(root, "root-append-child", RunCondition.OnSuccess);
        _AddRawChild(
            _AddRawChild(child, "root-append-grandchild", RunCondition.OnSuccess),
            "root-append-great-grandchild",
            RunCondition.OnSuccess
        );
        _AddRawChild(child, "root-append-catch", RunCondition.OnFailure);

        var rootId = await _AddRawTreeAsync(host, root, ct);

        var (deleted, seamCalls) = await _DeleteWithConcurrentAppendAsync(
            host,
            rootId,
            rootId,
            "root-appended-after-discovery",
            [rootId],
            ct
        );

        deleted.Should().Be(6);
        seamCalls.Should().Be(2, "the level-one append must force fresh discovery");
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
    }

    // Deleting a non-root subtree uses the same retry fence without widening the requested deletion to its ancestors
    // or sibling branches.
    [Fact]
    public virtual async Task deleting_a_mid_tree_node_retries_and_preserves_unrelated_rows()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-delete-mid-append", ct);
        var root = _NewRawNode("mid-root", FixedInstants.FarFuture);
        _AddRawChild(
            _AddRawChild(root, "mid-subtree", RunCondition.OnSuccess),
            "mid-grandchild",
            RunCondition.OnSuccess
        );
        _AddRawChild(root, "mid-sibling", RunCondition.OnFailure);

        var rootId = await _AddRawTreeAsync(host, root, ct);
        var rootChildren = await _ChildrenAsync(rootId, ct);
        var subtreeId = rootChildren.Single(x => x.Condition == RunCondition.OnSuccess).Id;
        var siblingId = rootChildren.Single(x => x.Condition == RunCondition.OnFailure).Id;

        var (deleted, seamCalls) = await _DeleteWithConcurrentAppendAsync(
            host,
            rootId,
            subtreeId,
            "mid-appended-after-discovery",
            [subtreeId],
            ct
        );

        deleted.Should().Be(3);
        seamCalls.Should().Be(2, "the subtree delete must retry with the appended child included");
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(2);
        (await _ReadNodeAsync(rootId, ct)).ParentId.Should().BeNull();
        (await _ChildrenAsync(rootId, ct)).Should().ContainSingle().Which.Id.Should().Be(siblingId);
    }

    // Provider half. A five-node linear chain plus a failure branch is claimed in one root claim: the recursive
    // CTE stamps EVERY descendant beyond the grandchild level with the root's owner + lease, and hydration rebuilds the
    // whole non-timed subtree to the configured depth. A two-level cap would leave the fourth/fifth nodes unstamped.
    [Fact]
    public virtual async Task deep_chain_claim_stamps_every_descendant_to_configured_depth()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-deep", ct);

        var builder = JobWorkflow.Start(
            _Payload("n1"),
            scheduledAt: new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        var n2 = builder.Root.Then(_Payload("n2"));
        var n3 = n2.Then(_Payload("n3"));
        n3.Then(_Payload("n4")).Then(_Payload("n5"));
        n3.Catch(_Payload("n3-catch")); // an off-branch at depth 4 proves both edge kinds hydrate/stamp.

        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

        // Hydration rebuilds the full non-timed subtree to MaxChainDepth (n1..n5 + n3-catch = 6 nodes).
        var candidates = await _PeekRootAsync(host, rootId, ct);
        var allIds = _FlattenIds(candidates.Single(x => x.Id == rootId)).ToArray();
        allIds.Should().HaveCount(6, "hydration must rebuild every non-timed descendant to the configured depth");

        // The recursive CTE claim stamps every one of them under a single owner + lease.
        var claimed = await host.Persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct);
        claimed.Should().Contain(x => x.Id == rootId);

        var rootRow = await _ReadNodeAsync(rootId, ct);
        rootRow.ActiveHolder.Should().NotBeNullOrWhiteSpace();
        rootRow.Lease.ExpiresAt.Should().NotBeNull();

        foreach (var id in allIds)
        {
            var row = await _ReadNodeAsync(id, ct);
            row.ActiveHolder.Should().Be(rootRow.ActiveHolder, "descendant {0} must be claimed with the root", id);
            row.Lease.ExpiresAt.Should().Be(rootRow.Lease.ExpiresAt, "descendant {0} must share the root's lease", id);
        }
    }

    // A chain enqueue that throws after buffering the whole tree rolls back atomically — no partial chain survives.
    [Fact]
    public virtual async Task chain_enqueue_rolls_back_atomically_leaving_no_rows()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync("chain-rollback", cancellationToken: ct);
        var chain = _BuildFourNodeChain();
        var sentinel = new InvalidOperationException("force rollback");

        var act = () =>
            fixture.RunCoordinatedTransactionAsync(
                host.Services,
                async (_, unitOfWork, _, _, innerCt) =>
                {
                    (await unitOfWork.Jobs.EnqueueAsync(chain, innerCt)).Should().NotBeEmpty();
                    // Abandon the scope after the whole tree is buffered: the transaction never commits.
                    throw sentinel;
                },
                ct
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(sentinel);
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
    }

    // unit.Jobs writes every node of the tree inside the unit's transaction, so the whole chain becomes visible
    // exactly when the unit commits, together with the unit's own domain write.
    [Fact]
    public virtual async Task chain_enqueue_through_the_unit_commits_every_node_with_the_unit()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "chain-commit",
            createProbeTable: true,
            cancellationToken: ct
        );
        var chain = _BuildFourNodeChain();
        var rootId = Guid.Empty;

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                await JobsCoordinationFixtureExtensions.InsertProbeRowAsync(connection, transaction, innerCt);
                rootId = await unitOfWork.Jobs.EnqueueAsync(chain, innerCt);
            },
            ct
        );

        // 4 workflow step rows + 1 hidden completion row.
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(5);
        (await fixture.CountProbeRowsAsync(ct)).Should().Be(1);
        var wf = await host.Scheduler.GetWorkflowAsync(rootId, ct);
        wf.Should().NotBeNull();
        wf!.Status.Should().Be(JobWorkflowStatus.Running);
        (await _ReadNodeAsync(rootId, ct)).ParentId.Should().BeNull();
        (await _ChildrenAsync(rootId, ct)).Should().HaveCount(2);
    }

    // The injected scheduler never enlists, so it owns the chain's atomicity itself: a database failure after the
    // first job-row insert has executed rolls back the whole tree, never leaving a root without its descendants.
    [Fact]
    public virtual async Task chain_enqueue_through_the_injected_scheduler_leaves_no_rows_when_the_write_fails()
    {
        var ct = AbortToken;
        const string faultMessage = "Injected failure after a time-job insert.";
        var armed = false;
        // Fails the first armed command that inserts time-job rows, after the database has executed it, so the rows
        // it wrote exist inside the open transaction when the failure surfaces.
        var fault = new DbCommandFailureInterceptor(
            static _ => new InvalidOperationException(faultMessage),
            command =>
                armed
                && command.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(fixture.QualifiedTimeJobsTable, StringComparison.Ordinal),
            DbCommandKinds.Reader | DbCommandKinds.NonQuery,
            faultPoint: DbFaultPoint.AfterExecution
        );
        await using var host = await fixture.StartHostAsync(
            "chain-autonomous-fault",
            interceptor: fault,
            cancellationToken: ct
        );
        var chain = _BuildFourNodeChain();
        armed = true;

        var enqueue = () => host.Scheduler.EnqueueAsync(chain, ct);

        await enqueue
            .Should()
            .ThrowAsync<DbUpdateException>()
            .WithInnerException(typeof(InvalidOperationException))
            .WithMessage(faultMessage);
        fault.Fired.Should().BeTrue("the failure must land after job rows reached the database");
        (await fixture.CountTimeJobsAsync(ct)).Should().Be(0);
    }

    // Gate. A due timed descendant is NOT claimable while its parent is still non-terminal — neither the main
    // peek nor the timed-out fallback may surface it.
    [Fact]
    public virtual async Task timed_child_is_not_claimable_while_parent_is_non_terminal()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-gate", ct);

        var builder = JobWorkflow.Start(
            _Payload("root"),
            scheduledAt: new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        builder.Root.Then(_Payload("timed"), scheduledAt: FixedInstants.LongPast); // due (past) timed child
        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var timedId = (await _ChildrenAsync(rootId, ct)).Single().Id;

        // Claim the root -> it is now Queued (non-terminal). The timed child is a boundary: never claimed with it.
        await _ClaimRootAsync(host, rootId, ct);
        (await _ReadNodeAsync(rootId, ct)).Status.Should().Be(JobStatus.Queued);

        (await host.Persistence.GetEarliestTimeJobsAsync(ct))
            .Jobs.Should()
            .NotContain(x => x.Id == timedId, "the parent gate keeps a due timed child out of the peek");
        (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Should()
            .NotContain(x => x.Id == timedId, "the fallback claim mirrors the same parent gate");
        (await _ReadNodeAsync(timedId, ct)).Status.Should().Be(JobStatus.Idle, "the gated child was never claimed");
    }

    // Realized + release. On parent success the matching timed OnSuccess child is released (a past-due one
    // re-stamped to now so the staleness-filtered peek claims it promptly), while the non-matching timed OnFailure
    // (Catch) sibling is skipped.
    [Fact]
    public virtual async Task parent_success_releases_timed_success_child_and_skips_timed_catch_child()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "chain-success",
            stopBackgroundRecovery: true,
            cancellationToken: ct
        );
        var pastDue = FixedInstants.LongPast;
        var builder = JobWorkflow.Start(
            _Payload("root"),
            scheduledAt: new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        builder.Root.Then(_Payload("on-success"), scheduledAt: pastDue);
        builder.Root.Catch(_Payload("on-failure"), scheduledAt: pastDue);
        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var children = await _ChildrenAsync(rootId, ct);
        var successId = children.Single(c => c.Condition == RunCondition.OnSuccess).Id;
        var failureId = children.Single(c => c.Condition == RunCondition.OnFailure).Id;

        var claimedRoot = await _ClaimRootAsync(host, rootId, ct);
        await _MarkTerminalAsync(host.Persistence, rootId, claimedRoot.Lease, JobStatus.Succeeded, ct);

        var beforeReconcile = await fixture.ReadStoreUtcNowAsync(ct);
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(rootId, ct);

        // Matching (OnSuccess) past-due child: released back to Idle, unowned, re-stamped to ~now, and claimable.
        var successRow = await _ReadNodeAsync(successId, ct);
        successRow.Status.Should().Be(JobStatus.Idle);
        successRow.ActiveHolder.Should().BeNull();
        successRow.SkippedReason.Should().BeNull();
        successRow.ScheduledAt.Should().NotBeNull();
        successRow
            .ScheduledAt!.Value.Should()
            .BeAfter(pastDue.AddMinutes(1), "the past-due matching child is re-stamped forward, not left stale");
        successRow.ScheduledAt.Value.Should().BeCloseTo(beforeReconcile, TimeSpan.FromSeconds(30));

        // The product re-stamped the child to ~now: either the 1-second peek window sees it or, if >1s elapsed on a
        // loaded host, the fallback sweep claims it. Neither path overwrites ScheduledAt.
        var peekedSuccess = (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        var successClaimable =
            Array.Exists(peekedSuccess, x => x.Id == successId)
            || (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct)).Any(x => x.Id == successId);
        successClaimable.Should().BeTrue("the released child is now claimable under the open parent gate");

        // Non-matching (OnFailure) child: skipped with the run-condition-mismatch reason.
        var failureRow = await _ReadNodeAsync(failureId, ct);
        failureRow.Status.Should().Be(JobStatus.Skipped);
        failureRow.SkippedReason.Should().Be(_RunConditionMismatchReason);
    }

    // Future. A matching timed child scheduled in the future is released on parent success but NOT re-stamped —
    // it keeps its own scheduled time (stays Idle until then) and only becomes claimable once that time arrives.
    [Fact]
    public virtual async Task future_timed_success_child_waits_for_its_own_time_then_becomes_claimable()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-future", ct);
        // An hour away, so a slow machine cannot reach it before the "still future" check below.
        var future = FixedInstants.FarFuture;
        var builder = JobWorkflow.Start(
            _Payload("root"),
            scheduledAt: new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        builder.Root.Then(_Payload("future-child"), scheduledAt: future);
        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var childId = (await _ChildrenAsync(rootId, ct)).Single().Id;

        var claimedRoot = await _ClaimRootAsync(host, rootId, ct);
        await _MarkTerminalAsync(host.Persistence, rootId, claimedRoot.Lease, JobStatus.Succeeded, ct);
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(rootId, ct);

        var row = await _ReadNodeAsync(childId, ct);
        row.Status.Should().Be(JobStatus.Idle);
        row.SkippedReason.Should().BeNull();
        row.ScheduledAt.Should().NotBeNull();
        row.ScheduledAt!.Value.Should()
            .BeCloseTo(
                future,
                TimeSpan.FromMilliseconds(50),
                "a future matching child keeps its own time, not re-stamped to now"
            );

        // While still future, the fallback must not fire it early.
        (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Should()
            .NotContain(x => x.Id == childId);

        // Once its own time passes, the open parent gate lets it be claimed.
        _ = await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(-60)} WHERE \"Id\" = @id;",
            ct,
            ("@id", childId)
        );
        (await _PollTimedOutUntilClaimedAsync(host.Persistence, childId, ct))
            .Should()
            .NotBeNull("the future child must run once its own scheduled time arrives");
    }

    // Realized + the poll-time safety net. On parent FAILURE the timed OnSuccess child (and its whole
    // subtree) is skipped, while the matching timed OnFailure (Catch) child is released.
    [Fact]
    public virtual async Task parent_failure_skips_timed_success_subtree_and_releases_timed_catch_child()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-failure", ct);
        var pastDue = FixedInstants.LongPast;
        var builder = JobWorkflow.Start(
            _Payload("root"),
            scheduledAt: new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        var onSuccess = builder.Root.Then(_Payload("on-success"), scheduledAt: pastDue);
        onSuccess.Then(_Payload("grandchild")); // non-timed descendant of the timed child, proves subtree cascade
        builder.Root.Catch(_Payload("on-failure"), scheduledAt: pastDue);
        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);

        var rootChildren = await _ChildrenAsync(rootId, ct);
        var successId = rootChildren.Single(c => c.Condition == RunCondition.OnSuccess).Id;
        var failureId = rootChildren.Single(c => c.Condition == RunCondition.OnFailure).Id;
        var grandchildId = (await _ChildrenAsync(successId, ct)).Single().Id;

        var claimedRoot = await _ClaimRootAsync(host, rootId, ct);
        await _MarkTerminalAsync(host.Persistence, rootId, claimedRoot.Lease, JobStatus.Failed, ct);

        // Skip-only safety net over the failed parent's timed children (return count not asserted because the
        // dead-node recovery bridge's unscoped reconcile may run first; durable row state is the contract).
        await host.Persistence.SkipStrandedTimedChildrenAsync(ct);

        (await _ReadNodeAsync(successId, ct)).Status.Should().Be(JobStatus.Skipped);
        (await _ReadNodeAsync(grandchildId, ct)).Status.Should().Be(JobStatus.Skipped);
        (await _ReadNodeAsync(failureId, ct)).Status.Should().Be(JobStatus.Idle);

        // Per-parent reconcile: releases the matching OnFailure (Catch) child.
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(rootId, ct);
        var failureRow = await _ReadNodeAsync(failureId, ct);
        failureRow.Status.Should().Be(JobStatus.Idle);
        failureRow.ActiveHolder.Should().BeNull();
        failureRow.ScheduledAt!.Value.Should().BeAfter(pastDue.AddMinutes(1));
        var peekedFailure = (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        var failureClaimable =
            Array.Exists(peekedFailure, x => x.Id == failureId)
            || (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct)).Any(x => x.Id == failureId);
        failureClaimable.Should().BeTrue("the released catch child is now claimable under the open parent gate");
    }

    // Provider level. A chain root claimed by a now-dead node with a lapsed lease is reclaimed to Idle by the
    // stalled-lease sweep, its still-Idle children are left untouched, and the chain is resumable.
    [Fact]
    public virtual async Task dead_node_reclaim_resumes_chain_without_skipping_children()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-reclaim", ct);
        // Due well ahead: the reclaim keeps the due time, and the peek drops a row more than a second overdue.
        var builder = JobWorkflow.Start(
            _Payload("root"),
            scheduledAt: (await fixture.ReadStoreUtcNowAsync(ct)).AddMinutes(1)
        );
        builder.Root.Then(_Payload("child")).Then(_Payload("grandchild"));
        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var childId = (await _ChildrenAsync(rootId, ct)).Single().Id;
        var grandchildId = (await _ChildrenAsync(childId, ct)).Single().Id;

        // Simulate a dead owner mid-chain: root InProgress with a lapsed lease, children still Idle.
        await _ForceClaimedAsync(rootId, "dead-node@1", FixedInstants.LongPast, ct, stampUpdatedAtToExpiry: true);

        (await host.Persistence.ReclaimStalledTimeJobsAsync(ct))
            .Total.Should()
            .BePositive("the stalled-lease sweep must reclaim the dead owner's running root");

        var rootRow = await _ReadNodeAsync(rootId, ct);
        rootRow.Status.Should().Be(JobStatus.Idle);
        rootRow.ActiveHolder.Should().BeNull();
        (await _ReadNodeAsync(childId, ct)).Status.Should().Be(JobStatus.Idle);
        (await _ReadNodeAsync(grandchildId, ct)).Status.Should().Be(JobStatus.Idle);
        (await host.Persistence.GetEarliestTimeJobsAsync(ct))
            .Jobs.Should()
            .Contain(x => x.Id == rootId, "the reclaimed chain root is resumable");
    }

    /// <summary>
    /// The immediate-dispatch path — a chain root with NO scheduled time, which is the default for
    /// <see cref="IJobScheduler.EnqueueAsync(JobWorkflow,System.Threading.CancellationToken)" /> — must lease the whole
    /// non-timed subtree, not just the root.
    /// </summary>
    [Fact]
    public virtual async Task immediate_acquire_leases_the_whole_non_timed_subtree()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-immediate", ct);

        // No scheduledAt anywhere: the root is immediately due and every descendant is a non-timed continuation.
        var builder = JobWorkflow.Start(_Payload("root"));
        builder.Root.Then(_Payload("child")).Then(_Payload("grandchild"));

        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var childId = (await _ChildrenAsync(rootId, ct)).Single().Id;
        var grandchildId = (await _ChildrenAsync(childId, ct)).Single().Id;

        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([rootId], ct);
        acquired.Should().ContainSingle(x => x.Id == rootId);

        var rootRow = await _ReadNodeAsync(rootId, ct);
        rootRow.Status.Should().Be(JobStatus.InProgress);
        rootRow.ActiveHolder.Should().NotBeNull();

        // Both descendants carry the same owner and exact deadline, and stay Idle until the executor recurses.
        foreach (var descendantId in new[] { childId, grandchildId })
        {
            var row = await _ReadNodeAsync(descendantId, ct);
            row.ActiveHolder.Should()
                .Be(rootRow.ActiveHolder, "an unleased descendant fails the executor's renewal fence");
            row.Lease.ExpiresAt.Should()
                .Be(rootRow.Lease.ExpiresAt, "descendants share the root's exact lease deadline");
            row.Status.Should().Be(JobStatus.Idle);
        }
    }

    /// <summary>
    /// Batched multi-root walk. The immediate-dispatch acquire leases the subtrees of EVERY root it
    /// acquired in ONE walk, attributing each discovered descendant back to the root whose lease it inherits.
    /// </summary>
    [Fact]
    public virtual async Task immediate_acquire_attributes_each_root_subtree_in_one_batched_walk()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-immediate-batch", ct);

        // Root A is two levels deep, root B is three — so level 2 of the walk carries only root B.
        var builderA = JobWorkflow.Start(_Payload("a-root"));
        builderA.Root.Then(_Payload("a-child"));
        var rootAId = await host.Scheduler.EnqueueAsync(builderA.Build(), ct);

        var builderB = JobWorkflow.Start(_Payload("b-root"));
        builderB.Root.Then(_Payload("b-child")).Then(_Payload("b-grandchild"));
        var rootBId = await host.Scheduler.EnqueueAsync(builderB.Build(), ct);

        var childAId = (await _ChildrenAsync(rootAId, ct)).Single().Id;
        var childBId = (await _ChildrenAsync(rootBId, ct)).Single().Id;
        var grandchildBId = (await _ChildrenAsync(childBId, ct)).Single().Id;

        var acquired = await host.Persistence.AcquireImmediateTimeJobsAsync([rootAId, rootBId], ct);
        acquired.Should().HaveCount(2, "both roots are immediately due and unclaimed");

        // Each returned tree is pruned to ITS OWN claimed set.
        _FlattenIds(acquired.Single(x => x.Id == rootAId))
            .Should()
            .BeEquivalentTo([rootAId, childAId], "the shallow root's claimed set is exactly its own subtree");
        _FlattenIds(acquired.Single(x => x.Id == rootBId))
            .Should()
            .BeEquivalentTo(
                [rootBId, childBId, grandchildBId],
                "the deep root keeps descending after the shallow root leaves the shared frontier"
            );

        // Every descendant carries ITS OWN root's owner and exact deadline.
        var rootARow = await _ReadNodeAsync(rootAId, ct);
        var rootBRow = await _ReadNodeAsync(rootBId, ct);
        rootARow.Status.Should().Be(JobStatus.InProgress);
        rootBRow.Status.Should().Be(JobStatus.InProgress);

        var childARow = await _ReadNodeAsync(childAId, ct);
        childARow.ActiveHolder.Should().Be(rootARow.ActiveHolder);
        childARow.Lease.ExpiresAt.Should().Be(rootARow.Lease.ExpiresAt, "a descendant copies its own root's deadline");
        childARow.Status.Should().Be(JobStatus.Idle);

        foreach (var id in new[] { childBId, grandchildBId })
        {
            var row = await _ReadNodeAsync(id, ct);
            row.ActiveHolder.Should().Be(rootBRow.ActiveHolder);
            row.Lease.ExpiresAt.Should().Be(rootBRow.Lease.ExpiresAt);
            row.Status.Should().Be(JobStatus.Idle);
        }
    }

    /// <summary>
    /// The batched walk. One root's ownership fence fails mid-walk (its lease is expired through the seam
    /// between the shared discovery SELECT and the per-root lease UPDATEs) while the other root's still holds.
    /// The failing root must drop out of the walk with its claimed set bounded to itself and NOT ONE descendant
    /// leased, while the healthy root keeps descending and gets its whole subtree attributed to it.
    /// </summary>
    [Fact]
    public virtual async Task batched_lease_walk_drops_the_fence_failed_root_and_keeps_the_other_subtree()
    {
        var ct = AbortToken;
        // Not started: the walk is driven directly with a fixed owner so the recovery bridge cannot race the leases.
        await using var host = await fixture.StartHostAsync("walk-batch-fence", start: false, cancellationToken: ct);
        const string owner = "walk@1";

        var healthyRoot = _NewJob("walk-healthy", scheduledAt: null);
        var healthyChild = _NewChild(healthyRoot.Id, RunCondition.OnSuccess, scheduledAt: null);
        var healthyGrandchild = _NewChild(healthyChild.Id, RunCondition.OnSuccess, scheduledAt: null);
        var fencedRoot = _NewJob("walk-fenced", scheduledAt: null);
        var fencedChild = _NewChild(fencedRoot.Id, RunCondition.OnSuccess, scheduledAt: null);
        await host.Persistence.AddTimeJobsAsync(
            [healthyRoot, healthyChild, healthyGrandchild, fencedRoot, fencedChild],
            ct
        );

        var healthyGrant = await _ForceClaimedAsync(healthyRoot.Id, owner, FixedInstants.FarFuture, ct);
        var fencedGrant = await _ForceClaimedAsync(fencedRoot.Id, owner, FixedInstants.FarFuture, ct);

        var factory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var dbContext = await factory.CreateDbContextAsync(ct);

        var claimedIdsByRoot = await JobsSubtreeLeaseWalk.LeaseNonTimedDescendantsAsync(
            dbContext,
            [healthyGrant, fencedGrant],
            owner,
            TimeSpan.FromMinutes(5),
            SchedulerOptionsBuilder.DefaultMaxChainDepth,
            // Expire ONLY the fenced root's lease so its EXISTS(root owned by me, lease unexpired) fails.
            async () =>
                _ = await fixture.ExecuteSqlAsync(
                    $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseExpiresAt\" = @past WHERE \"Id\" = @id;",
                    ct,
                    ("@past", FixedInstants.LongPast),
                    ("@id", fencedRoot.Id)
                ),
            cancellationToken: ct
        );

        claimedIdsByRoot[healthyRoot.Id]
            .Keys.Should()
            .BeEquivalentTo(
                [healthyRoot.Id, healthyChild.Id, healthyGrandchild.Id],
                "one root losing its lease must not truncate another root's walk"
            );
        claimedIdsByRoot[fencedRoot.Id]
            .Keys.Should()
            .BeEquivalentTo(
                [fencedRoot.Id],
                "the fenced root's claim is bounded to itself — the caller prunes its hydrated tree to that set"
            );

        var fencedChildRow = await _ReadNodeAsync(fencedChild.Id, ct);
        fencedChildRow.Status.Should().Be(JobStatus.Idle);
        fencedChildRow.ActiveHolder.Should().BeNull("a descendant must never be leased when its root's fence fails");

        var healthyRootRow = await _ReadNodeAsync(healthyRoot.Id, ct);
        foreach (var id in new[] { healthyChild.Id, healthyGrandchild.Id })
        {
            var row = await _ReadNodeAsync(id, ct);
            row.ActiveHolder.Should().Be(owner);
            row.Lease.ExpiresAt.Should().Be(healthyRootRow.Lease.ExpiresAt);
        }
    }

    /// <summary>
    /// The poll-time safety-net sweep bounds its SELECTION at one batch, so a large stranded backlog
    /// drains monotonically across sweeps — and matching (release-side) children never starve mismatched rows.
    /// </summary>
    [Fact]
    public virtual async Task bounded_sweep_drains_a_large_mismatched_backlog_without_starving_on_matching_children()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-sweep-bound", start: false, cancellationToken: ct);
        var persistence = host.Persistence;

        const int cap = JobsClaimStrategyDefaults.MaxClaimBatchSize;
        var pastDue = FixedInstants.LongPast;

        // Parent terminalizes as Failed: OnSuccess children mismatch (skip side), OnFailure children match (release side).
        var parent = _NewJob("sweep-parent", scheduledAt: pastDue);
        var mismatched = Enumerable
            .Range(0, cap + 5)
            .Select(_ => _NewChild(parent.Id, RunCondition.OnSuccess, pastDue))
            .ToArray();
        var matching = Enumerable
            .Range(0, 10)
            .Select(_ => _NewChild(parent.Id, RunCondition.OnFailure, pastDue))
            .ToArray();

        await persistence.AddTimeJobsAsync([parent, .. mismatched, .. matching], ct);
        await _SetStatusAsync(parent.Id, JobStatus.Failed, ct);

        // First sweep is bounded to exactly one batch of mismatched leaves (no subtree, so no cascade).
        var firstSkip = await persistence.SkipStrandedTimedChildrenAsync(ct);
        firstSkip.Should().Be(cap, "the sweep bounds its selection at one batch, not the whole backlog");

        var total = firstSkip;
        for (var i = 0; i < 5 && total < mismatched.Length; i++)
        {
            total += await persistence.SkipStrandedTimedChildrenAsync(ct);
        }

        total.Should().Be(mismatched.Length, "every mismatched child drains across successive sweeps");

        foreach (var m in mismatched)
        {
            (await _ReadNodeAsync(m.Id, ct)).Status.Should().Be(JobStatus.Skipped);
        }

        foreach (var m in matching)
        {
            (await _ReadNodeAsync(m.Id, ct))
                .Status.Should()
                .Be(JobStatus.Idle, "matching children are the release side; the skip-only sweep never touches them");
        }
    }

    /// <summary>
    /// The sweep bounds only its SELECTION; the subtree cascade under a skipped mismatched child is UNCAPPED.
    /// </summary>
    [Fact]
    public virtual async Task bounded_sweep_skips_a_mismatched_child_whole_subtree_in_one_pass()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("chain-sweep-cascade", start: false, cancellationToken: ct);
        var pastDue = FixedInstants.LongPast;

        var parent = _NewJob("cascade-parent", scheduledAt: pastDue);
        var mismatchedChild = _NewChild(parent.Id, RunCondition.OnSuccess, pastDue);
        var subtree = Enumerable
            .Range(0, 25)
            .Select(_ => _NewChild(mismatchedChild.Id, RunCondition.OnSuccess, scheduledAt: null))
            .ToArray();

        await host.Persistence.AddTimeJobsAsync([parent, mismatchedChild, .. subtree], ct);
        await _SetStatusAsync(parent.Id, JobStatus.Failed, ct);

        (await host.Persistence.SkipStrandedTimedChildrenAsync(ct))
            .Should()
            .Be(1 + subtree.Length, "the direct mismatch plus its whole uncapped subtree skip in one sweep");

        (await _ReadNodeAsync(mismatchedChild.Id, ct)).Status.Should().Be(JobStatus.Skipped);
        foreach (var d in subtree)
        {
            (await _ReadNodeAsync(d.Id, ct)).Status.Should().Be(JobStatus.Skipped, "the cascade is uncapped");
        }
    }

    /// <summary>
    /// CAS frontier fence. After the root is stamped, each descendant lease UPDATE re-asserts
    /// <c>EXISTS(root still owned by me AND lease unexpired)</c>. If root ownership is lost mid-walk — either the lease
    /// expires (<c>stolenByPeer = false</c>) or another node steals the root (<c>stolenByPeer = true</c>) — the fence
    /// must reject every descendant so no orphaned tail is leased.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task cas_frontier_fence_rejects_descendants_when_root_ownership_is_lost_mid_walk(
        bool stolenByPeer
    )
    {
        var ct = AbortToken;
        // Started so the peek's owner gate is satisfied; recovery bridge never reclaims our fixed cas@1 owner.
        await using var host = await fixture.StartHostAsync("cas-fence", ct);

        var root = _NewJob("cas-root", new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var child = _NewChild(root.Id, RunCondition.OnSuccess, scheduledAt: null);
        var grandchild = _NewChild(child.Id, RunCondition.OnSuccess, scheduledAt: null);
        await host.Persistence.AddTimeJobsAsync([root, child, grandchild], ct);

        var candidates = await _PeekRootAsync(host, root.Id, ct);

        // The seam fires between the root claim and the first descendant lease and invalidates root ownership.
        var cas = _BuildCas(
            host,
            "cas@1",
            stolenByPeer
                ? async () =>
                    _ = await fixture.ExecuteSqlAsync(
                        $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseGeneration\" = \"LeaseGeneration\" + 1, "
                            + "\"LeaseHolder\" = @thief, \"LeaseTakeoverCount\" = \"LeaseTakeoverCount\" + 1 "
                            + "WHERE \"Id\" = @id;",
                        ct,
                        ("@thief", "thief@9"),
                        ("@id", root.Id)
                    )
                : async () =>
                    _ = await fixture.ExecuteSqlAsync(
                        $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"LeaseExpiresAt\" = @past WHERE \"Id\" = @id;",
                        ct,
                        ("@past", FixedInstants.LongPast),
                        ("@id", root.Id)
                    )
        );

        var claimed = await cas.ClaimTimeJobsAsync(candidates, ct).ToArrayAsync(ct);

        // The root was stamped before the seam, so it is still returned — but pruned to itself, with NO leased tail.
        var claimedRoot = claimed.Should().ContainSingle(x => x.Id == root.Id).Subject;
        claimedRoot.Children.Should().BeEmpty("the fence rejected every descendant once root ownership was lost");

        foreach (var id in new[] { child.Id, grandchild.Id })
        {
            var row = await _ReadNodeAsync(id, ct);
            row.Status.Should().Be(JobStatus.Idle);
            row.ActiveHolder.Should().BeNull("a descendant must never be leased when the root fence fails");
        }
    }

    /// <summary>
    /// Root CAS + PruneToClaimedSet. Two owners race the same root through the CAS tree claim. The root's
    /// optimistic <c>UpdatedAt</c> gate lets exactly one win; the loser claims nothing and no node is split.
    /// </summary>
    [Fact]
    public virtual async Task two_owner_root_race_leaves_no_split_ownership()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cas-race", ct);

        var root = _NewJob("race-root", new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var child = _NewChild(root.Id, RunCondition.OnSuccess, scheduledAt: null);
        await host.Persistence.AddTimeJobsAsync([root, child], ct);

        // Each owner peeks its OWN candidate snapshot — same persisted UpdatedAt, distinct objects.
        var candidatesA = await _PeekRootAsync(host, root.Id, ct);
        var candidatesB = await _PeekRootAsync(host, root.Id, ct);

        var claimedByA = await _BuildCas(host, "owner-a@1").ClaimTimeJobsAsync(candidatesA, ct).ToArrayAsync(ct);
        var claimedByB = await _BuildCas(host, "owner-b@1").ClaimTimeJobsAsync(candidatesB, ct).ToArrayAsync(ct);

        (claimedByA.Length + claimedByB.Length)
            .Should()
            .Be(1, "the root's optimistic UpdatedAt gate lets exactly one owner claim it");

        var rootRow = await _ReadNodeAsync(root.Id, ct);
        rootRow.ActiveHolder.Should().BeOneOf("owner-a@1", "owner-b@1");
        (await _ReadNodeAsync(child.Id, ct))
            .ActiveHolder.Should()
            .Be(rootRow.ActiveHolder, "the child must belong to the same owner that won the root");
    }

    /// <summary>
    /// A released root leaves its non-timed children Idle under the releasing owner's still-live lease. The next
    /// owner's generic-EF tree claim must take them with the root, as the native recursive-CTE claim does.
    /// </summary>
    [Fact]
    public virtual async Task cas_claim_takes_the_children_a_released_root_left_leased_to_its_previous_owner()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("cas-release", ct);

        var root = _NewJob("release-root", new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var child = _NewChild(root.Id, RunCondition.OnSuccess, scheduledAt: null);
        var grandchild = _NewChild(child.Id, RunCondition.OnSuccess, scheduledAt: null);
        await host.Persistence.AddTimeJobsAsync([root, child, grandchild], ct);

        var claimedByA = await _BuildCas(host, "owner-a@1")
            .ClaimTimeJobsAsync(await _PeekRootAsync(host, root.Id, ct), ct)
            .ToArrayAsync(ct);
        _FlattenIds(claimedByA.Should().ContainSingle().Subject)
            .Should()
            .BeEquivalentTo([root.Id, child.Id, grandchild.Id]);

        // Owner A's tick fails before it starts the root, so it hands back what it claimed but did not start.
        await host.Persistence.ReleaseAcquiredTimeJobsAsync(
            [JobsLeaseTables.TimeJob(claimedByA[0].Id, claimedByA[0].Lease.Generation)],
            "owner-a@1",
            ct
        );
        (await _ReadNodeAsync(root.Id, ct)).Status.Should().Be(JobStatus.Idle);

        var claimedByB = await _BuildCas(host, "owner-b@1")
            .ClaimTimeJobsAsync(await _PeekRootAsync(host, root.Id, ct), ct)
            .ToArrayAsync(ct);

        _FlattenIds(claimedByB.Should().ContainSingle().Subject)
            .Should()
            .BeEquivalentTo([root.Id, child.Id, grandchild.Id], "the new owner runs the whole tree");
        (await _ReadNodeAsync(child.Id, ct)).ActiveHolder.Should().Be("owner-b@1");
        (await _ReadNodeAsync(grandchild.Id, ct)).ActiveHolder.Should().Be("owner-b@1");
    }

    /// <summary>
    /// A chain's non-timed children wait Idle under the root's claim, with the root's deadline, until the root ends.
    /// The root's renewal must slide that deadline for its whole claimed subtree.
    /// </summary>
    [Fact]
    public virtual async Task renewing_a_running_root_slides_its_claimed_subtree()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "chain-renew",
            stopBackgroundRecovery: true,
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        var root = _NewJob("renew-root", new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var child = _NewChild(root.Id, RunCondition.OnSuccess, scheduledAt: null);
        var grandchild = _NewChild(child.Id, RunCondition.OnSuccess, scheduledAt: null);
        var timedChild = _NewChild(root.Id, RunCondition.OnFailure, FixedInstants.FarFuture);
        await persistence.AddTimeJobsAsync([root, child, grandchild, timedChild], ct);

        var claimed = await _ClaimRootAsync(host, root.Id, ct);
        var owner = claimed.Lease.Holder!;
        var rootRow = JobsLeaseTables.TimeJob(root.Id, claimed.Lease.Generation);
        var start = new JobExecutionState { FunctionName = "chain", ClaimOwner = owner }.SetProperty(
            x => x.Status,
            JobStatus.InProgress
        );
        (await persistence.UpdateTimeJobsWithUnifiedContextAsync([rootRow], start, ct)).Should().Equal(root.Id);

        // The claim and the renewal each add the lease to the store clock, which moves in steps of a few milliseconds
        // on SQL Server, so both can compute the same deadline. The claimed deadlines move back first: a renewal that
        // slid nothing then still shows the older one.
        var claimTimeDeadline = (await _ReadNodeAsync(child.Id, ct)).Lease.ExpiresAt!.Value;

        foreach (var id in new[] { root.Id, child.Id, grandchild.Id })
        {
            var lease = (await _ReadNodeAsync(id, ct)).Lease;
            await fixture.OverwriteLeaseAsync(
                fixture.QualifiedTimeJobsTable,
                id,
                lease with
                {
                    ExpiresAt = claimTimeDeadline.AddMinutes(-1),
                },
                ct
            );
        }

        (await persistence.RenewTimeJobLeaseAsync(rootRow, owner, cancellationToken: ct))
            .Should()
            .Be(JobLeaseRenewalResult.Active);

        var renewedRoot = await _ReadNodeAsync(root.Id, ct);
        renewedRoot
            .Lease.ExpiresAt.Should()
            .BeOnOrAfter(claimTimeDeadline, "the renewal grants a full lease from the store's present");
        (await _ReadNodeAsync(child.Id, ct))
            .Lease.ExpiresAt.Should()
            .Be(renewedRoot.Lease.ExpiresAt, "the renewal slides the claimed child with its root");
        (await _ReadNodeAsync(grandchild.Id, ct)).Lease.ExpiresAt.Should().Be(renewedRoot.Lease.ExpiresAt);
        (await _ReadNodeAsync(timedChild.Id, ct))
            .ActiveHolder.Should()
            .BeNull("a timed child is claimed on its own, never with the root's tree");
    }

    /// <summary>
    /// Native-CTE contention. Two nodes race the same ≥2-node chain root through the fixtures' NORMAL strategy
    /// selection: exactly one node wins the root AND its whole descendant subtree in a single instant.
    /// </summary>
    [Fact]
    public virtual async Task native_claim_contention_gives_one_owner_the_whole_subtree()
    {
        var ct = AbortToken;
        await using var hostA = await fixture.StartHostAsync("native-a", ct);
        await using var hostB = await fixture.StartPeerHostAsync("native-b", ct);

        var root = _NewJob("native-root", new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var child = _NewChild(root.Id, RunCondition.OnSuccess, scheduledAt: null);
        var grandchild = _NewChild(child.Id, RunCondition.OnSuccess, scheduledAt: null);
        await hostA.Persistence.AddTimeJobsAsync([root, child, grandchild], ct);

        // Each node peeks its own snapshot (same persisted UpdatedAt, distinct objects) before either claims.
        var candA = await _PeekRootAsync(hostA, root.Id, ct);
        var candB = await _PeekRootAsync(hostB, root.Id, ct);

        var claimedA = await hostA.Persistence.QueueTimeJobsAsync(candA, ct).ToArrayAsync(ct);
        var claimedB = await hostB.Persistence.QueueTimeJobsAsync(candB, ct).ToArrayAsync(ct);

        (claimedA.Length + claimedB.Length)
            .Should()
            .Be(1, "the recursive-CTE claim's root CAS lets exactly one node win");

        var rootRow = await _ReadNodeAsync(root.Id, ct);
        rootRow.ActiveHolder.Should().NotBeNullOrWhiteSpace();

        foreach (var id in new[] { child.Id, grandchild.Id })
        {
            var row = await _ReadNodeAsync(id, ct);
            row.ActiveHolder.Should().Be(rootRow.ActiveHolder, "descendants belong to the node that won the root");
            row.Lease.ExpiresAt.Should()
                .Be(rootRow.Lease.ExpiresAt, "descendants carry the root's exact lease deadline");
        }
    }

    /// <summary>
    /// Native-SQL gate parity. Replays the shared gate grid (every <see cref="RunCondition"/> including the
    /// non-gated ones and <see langword="null"/> × every terminal status plus a non-terminal control) against the
    /// provider's <c>TimedChildGateSql</c>, which is embedded in the native timed-out fallback claim.
    /// </summary>
    [Fact]
    public virtual async Task native_sql_gate_matches_the_shared_rules_across_the_grid()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "gate-grid",
            stopBackgroundRecovery: true,
            cancellationToken: ct
        );
        var pastDue = FixedInstants.LongPast;

        RunCondition?[] conditions =
        [
            null,
            RunCondition.InProgress,
            RunCondition.OnSuccess,
            RunCondition.OnFailure,
            RunCondition.OnCancelled,
            RunCondition.OnFailureOrCancelled,
            RunCondition.OnAnyCompletedStatus,
        ];
        JobStatus[] statuses =
        [
            JobStatus.Succeeded,
            JobStatus.DueDone,
            JobStatus.Failed,
            JobStatus.Cancelled,
            JobStatus.Skipped,
            JobStatus.Queued,
        ];

        var seed = new List<TimeJobEntity>();
        var expectedClaimed = new Dictionary<Guid, bool>();
        foreach (var status in statuses)
        {
            foreach (var condition in conditions)
            {
                // Parent is non-timed (never a fallback candidate itself) and carries the grid status.
                var parent = _NewJob("grid-parent", scheduledAt: null);
                parent.Status = status;

                // Child is an idle, past-due timed descendant carrying the grid run condition.
                var child = _NewJob("grid-child", pastDue);
                child.ParentId = parent.Id;
                child.RunCondition = condition;

                seed.Add(parent);
                seed.Add(child);

                var gated = ChainRunConditionRules.IsParentTerminalGated(condition);
                expectedClaimed[child.Id] = !gated || ChainRunConditionRules.ParentTerminalMatches(condition, status);
            }
        }

        await host.Persistence.AddTimeJobsAsync([.. seed], ct);

        // The native timed-out fallback claim embeds TimedChildGateSql; a child is claimed iff the gate admits it.
        var claimedIds = (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Select(x => x.Id)
            .ToHashSet();

        foreach (var (childId, expected) in expectedClaimed)
        {
            var child = seed.Single(x => x.Id == childId);
            var parent = seed.Single(x => x.Id == child.ParentId);
            var storedChild = claimedIds.Contains(childId) == expected ? null : await _ReadNodeAsync(childId, ct);
            var storedParent = storedChild is null ? null : await _ReadNodeAsync(parent.Id, ct);
            claimedIds
                .Contains(childId)
                .Should()
                .Be(
                    expected,
                    "native-SQL gate parity for child {0}, condition {1}, parent status {2}; claimed {3} of {4} expected rows; stored child {5}, stored parent {6}",
                    childId,
                    child.RunCondition,
                    parent.Status,
                    claimedIds.Count,
                    expectedClaimed.Count(x => x.Value),
                    storedChild,
                    storedParent
                );
        }
    }

    /// <summary>
    /// A timed descendant whose parent reached <see cref="JobStatus.Skipped" /> must itself be skipped by the
    /// safety net — <c>Skipped</c> is a terminal state that satisfies no run condition.
    /// </summary>
    [Fact]
    public virtual async Task timed_child_of_a_skipped_parent_is_swept_to_skipped()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("skipped-parent", start: false, cancellationToken: ct);
        var pastDue = FixedInstants.LongPast;

        var skippedParent = _NewJob("skipped-parent", scheduledAt: null);
        skippedParent.Status = JobStatus.Skipped;
        var timedChild = _NewChild(skippedParent.Id, RunCondition.OnSuccess, pastDue);
        var grandchild = _NewChild(timedChild.Id, RunCondition.OnSuccess, scheduledAt: null);
        await host.Persistence.AddTimeJobsAsync([skippedParent, timedChild, grandchild], ct);

        await host.Persistence.SkipStrandedTimedChildrenAsync(ct);

        (await _ReadNodeAsync(timedChild.Id, ct))
            .Status.Should()
            .Be(JobStatus.Skipped, "a timed child under a Skipped parent matches no run condition and is swept");
        (await _ReadNodeAsync(grandchild.Id, ct))
            .Status.Should()
            .Be(JobStatus.Skipped, "and its subtree cascades to Skipped with it");
    }

    /// <summary>
    /// A join is claimable only once every branch of its group has ended, on the peek, the immediate acquire, and the
    /// fallback claim alike. The release after the last branch makes it claimable, and it reads each branch's outcome.
    /// A stored branch takes no new child.
    /// </summary>
    [Fact]
    public virtual async Task join_waits_for_its_whole_group_on_every_claim_path()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "join-gate",
            stopBackgroundRecovery: true,
            cancellationToken: ct
        );

        // given: a fan-out of two branches and a join, whose fan-out node succeeded
        // A future root stays out of the enqueue's immediate dispatch; each claim below makes its row due itself.
        var builder = JobWorkflow.Start(
            _Payload("start"),
            scheduledAt: new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        builder.Root.FanOut(b => b.Add(_Payload("a")).Add(_Payload("b"))).Join(_Payload("join"));
        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var rows = new List<TimeJobEntity>();
        foreach (var (id, _) in await _ChildrenAsync(rootId, ct))
        {
            rows.Add((await host.Persistence.GetTimeJobByIdAsync(id, ct))!);
        }

        var join = rows.Single(x => x.JoinPolicy is not null);
        join.JoinPolicy.Should().Be(JoinPolicy.AllSucceeded);
        var branches = rows.Where(x => x.JoinPolicy is null).ToArray();
        branches.Should().HaveCount(2).And.OnlyContain(x => x.JoinId == join.Id && x.ScheduledAt != null);

        var claimedRoot = await _ClaimRootAsync(host, rootId, ct);
        await _MarkTerminalAsync(host.Persistence, rootId, claimedRoot.Lease, JobStatus.Succeeded, ct);
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(rootId, ct);

        // The join is due, so only the group gate can keep it from a claim.
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowSqlExpression} WHERE \"Id\" = @id;",
            ct,
            ("@id", join.Id)
        );

        // when: one branch failed and the other has not run
        var first = await _ClaimRootAsync(host, branches[0].Id, ct);
        await _MarkTerminalAsync(host.Persistence, branches[0].Id, first.Lease, JobStatus.Failed, ct);
        await host.Persistence.ReleaseCompletedJoinAsync(rootId, ct);

        // then: no claim path takes the join
        (await host.Persistence.GetEarliestTimeJobsAsync(ct))
            .Jobs.Should()
            .NotContain(x => x.Id == join.Id, "a join waits for every branch of its group");
        (await host.Persistence.AcquireImmediateTimeJobsAsync([join.Id], ct)).Should().BeEmpty();
        (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
            .Should()
            .NotContain(x => x.Id == join.Id, "the fallback claim applies the same group gate");
        (await _ReadNodeAsync(join.Id, ct)).Status.Should().Be(JobStatus.Idle);

        // and a stored branch takes no new child
        var attached = _NewChild(branches[1].Id, RunCondition.OnSuccess, scheduledAt: null);
        var attach = async () => await host.Persistence.AddTimeJobsAsync([attached], ct);
        await attach.Should().ThrowAsync<InvalidOperationException>();

        // when: the last branch succeeds and its release runs
        var second = await _ClaimRootAsync(host, branches[1].Id, ct);
        await _MarkTerminalAsync(host.Persistence, branches[1].Id, second.Lease, JobStatus.Succeeded, ct);
        await host.Persistence.ReleaseCompletedJoinAsync(rootId, ct);

        // then: the join is claimable and reads both outcomes
        (await _PeekRootAsync(host, join.Id, ct)).Should().Contain(x => x.Id == join.Id);
        (await host.Persistence.GetJoinBranchesAsync(join.Id, ct))
            .Select(x => (x.Id, x.Status))
            .Should()
            .BeEquivalentTo([(branches[0].Id, JobStatus.Failed), (branches[1].Id, JobStatus.Succeeded)]);
    }

    /// <summary>
    /// Cancelling a fan-out node after it succeeded ends its waiting group rows Cancelled and records a request on the
    /// claimed ones. A reclaim then ends a cancel-requested group row Cancelled, whatever its node-death policy, on the
    /// dead-node sweep and the stalled-lease sweep alike.
    /// </summary>
    [Fact]
    public virtual async Task group_cancel_ends_waiting_rows_and_reclaim_ends_requested_ones()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "join-cancel",
            stopBackgroundRecovery: true,
            cancellationToken: ct
        );

        // given: a fan-out of three branches whose node succeeded, with two branches claimed
        var builder = JobWorkflow.Start(
            _Payload("start"),
            scheduledAt: new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        builder
            .Root.FanOut(b => b.Add(_Payload("a")).Add(_Payload("b")).Add(_Payload("c")))
            .Join(_Payload("join"), JoinPolicy.AllCompleted);
        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var rows = new List<TimeJobEntity>();
        foreach (var (id, _) in await _ChildrenAsync(rootId, ct))
        {
            rows.Add((await host.Persistence.GetTimeJobByIdAsync(id, ct))!);
        }

        var join = rows.Single(x => x.JoinPolicy is not null);
        var branches = rows.Where(x => x.JoinPolicy is null).OrderBy(x => x.Id).ToArray();
        var claimedRoot = await _ClaimRootAsync(host, rootId, ct);
        await _MarkTerminalAsync(host.Persistence, rootId, claimedRoot.Lease, JobStatus.Succeeded, ct);
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(rootId, ct);
        var queued = await _ClaimOnlyAsync(host, branches[0].Id, ct);
        var running = await _ClaimOnlyAsync(host, branches[1].Id, ct);

        // when: the succeeded fan-out node's group is cancelled
        (await host.Persistence.RequestTimeJobCancellationAsync(rootId, ct))
            .Should()
            .BeFalse("a succeeded row takes no single-row cancel");
        var result = await host.Persistence.RequestJoinGroupCancellationAsync(rootId, ct);

        // then: the waiting rows ended Cancelled and the claimed ones carry the request
        result.Accepted.Should().BeTrue();
        result.CancelledIds.Should().BeEquivalentTo([join.Id, branches[2].Id]);
        (await _ReadNodeAsync(join.Id, ct)).Status.Should().Be(JobStatus.Cancelled);
        (await _ReadNodeAsync(branches[2].Id, ct)).Status.Should().Be(JobStatus.Cancelled);
        foreach (var claimed in new[] { queued, running })
        {
            var stored = (await host.Persistence.GetTimeJobByIdAsync(claimed.Id, ct))!;
            stored.Status.Should().Be(claimed.Status, "a claimed branch is cancelled cooperatively");
            stored.CancelRequested.Should().BeTrue();
        }

        (await host.Persistence.RequestJoinGroupCancellationAsync(rootId, ct))
            .Accepted.Should()
            .BeFalse("the join already ended");

        // when: one claimed branch is running with a lapsed lease, and the other's node dies before it starts
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = 'InProgress', \"LeaseExpiresAt\" = @past "
                + "WHERE \"Id\" = @id;",
            ct,
            ("@past", new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            ("@id", running.Id)
        );
        var stalled = await host.Persistence.ReclaimStalledTimeJobsAsync(ct);
        var dead = await host.Persistence.ReleaseDeadNodeTimeJobResourcesAsync(queued.Lease.Holder!, ct);

        // then: both end Cancelled instead of following their node-death policy
        stalled.Cancelled.Should().Be(1);
        dead.Cancelled.Should().Be(1);
        (await _ReadNodeAsync(running.Id, ct)).Status.Should().Be(JobStatus.Cancelled);
        (await _ReadNodeAsync(queued.Id, ct)).Status.Should().Be(JobStatus.Cancelled);
    }

    /// <summary>
    /// A join a node claimed before the group cancel keeps its claim and carries the request, which its executor reads
    /// before it runs. A join whose release was lost after its last branch, as in a crash right after that branch's
    /// terminal write, is still overdue, so the fallback claim takes it.
    /// </summary>
    [Fact]
    public virtual async Task a_claimed_join_takes_a_group_cancel_and_a_lost_release_falls_back_to_the_overdue_claim()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "join-recovery",
            stopBackgroundRecovery: true,
            cancellationToken: ct
        );

        // given: two fan-outs whose nodes succeeded and whose branches all ended, with no release run after them
        var (claimedRootId, claimedJoinId) = await _EndedGroupAsync(host, ct);
        var (_, lostJoinId) = await _EndedGroupAsync(host, ct);

        // when: one join is claimed by a node, then its group is cancelled
        var claimed = await _ClaimOnlyAsync(host, claimedJoinId, ct);
        var result = await host.Persistence.RequestJoinGroupCancellationAsync(claimedRootId, ct);

        // then: the claim stands and the request is recorded
        result.Accepted.Should().BeTrue();
        result.CancelledIds.Should().BeEmpty("the claimed join ends when its executor reads the request");
        var stored = (await host.Persistence.GetTimeJobByIdAsync(claimed.Id, ct))!;
        stored.Status.Should().Be(claimed.Status);
        stored.CancelRequested.Should().BeTrue();

        // when: the other join is overdue and the fallback claim runs
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(-60)} WHERE \"Id\" = @id;",
            ct,
            ("@id", lostJoinId)
        );
        var fallback = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

        // then: it takes the join
        fallback.Should().Contain(x => x.Id == lostJoinId);
    }

    // A fan-out of two branches into a join, whose node and branches have all succeeded, with no join release run.
    private async Task<(Guid RootId, Guid JoinId)> _EndedGroupAsync(StartedJobsHost host, CancellationToken ct)
    {
        // A future root stays out of the enqueue's immediate dispatch, and its group takes the same time.
        var builder = JobWorkflow.Start(
            _Payload("start"),
            scheduledAt: new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
        );
        builder.Root.FanOut(b => b.Add(_Payload("a")).Add(_Payload("b"))).Join(_Payload("join"));
        var rootId = await host.Scheduler.EnqueueAsync(builder.Build(), ct);
        var rows = new List<TimeJobEntity>();
        foreach (var (id, _) in await _ChildrenAsync(rootId, ct))
        {
            rows.Add((await host.Persistence.GetTimeJobByIdAsync(id, ct))!);
        }

        var claimedRoot = await _ClaimRootAsync(host, rootId, ct);
        await _MarkTerminalAsync(host.Persistence, rootId, claimedRoot.Lease, JobStatus.Succeeded, ct);
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(rootId, ct);
        foreach (var branch in rows.Where(x => x.JoinPolicy is null))
        {
            var claimed = await _ClaimOnlyAsync(host, branch.Id, ct);
            await _MarkTerminalAsync(host.Persistence, branch.Id, claimed.Lease, JobStatus.Succeeded, ct);
        }

        return (rootId, rows.Single(x => x.JoinPolicy is not null).Id);
    }

    /// <summary>The fan-out scenarios every store runs, through a host that executes the workflow.</summary>
    [Theory]
    [InlineData(nameof(JobsJoinScenarios.JoinRunsOnceAfterItsLastBranchAsync))]
    [InlineData(nameof(JobsJoinScenarios.UnmetAllSucceededFailsTheJoinAndRunsItsCatchAsync))]
    [InlineData(nameof(JobsJoinScenarios.AllCompletedJoinReadsMixedOutcomesAsync))]
    [InlineData(nameof(JobsJoinScenarios.StoredGroupRefusesShapeChangesAsync))]
    [InlineData(nameof(JobsJoinScenarios.CancellingASucceededFanOutCancelsItsGroupAsync))]
    public virtual async Task fan_out_runs_its_join_by_the_group_outcome(string scenario)
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "join-run",
            configureJobs: jobs =>
                jobs.AddModule<JoinJobsModule>()
                    .ConfigureScheduler(scheduler =>
                        scheduler.CancellationObservationInterval = TimeSpan.FromMilliseconds(50)
                    ),
            runBackgroundServices: true,
            cancellationToken: ct
        );

        Func<IServiceProvider, CancellationToken, Task> run = scenario switch
        {
            nameof(JobsJoinScenarios.JoinRunsOnceAfterItsLastBranchAsync) =>
                JobsJoinScenarios.JoinRunsOnceAfterItsLastBranchAsync,
            nameof(JobsJoinScenarios.UnmetAllSucceededFailsTheJoinAndRunsItsCatchAsync) =>
                JobsJoinScenarios.UnmetAllSucceededFailsTheJoinAndRunsItsCatchAsync,
            nameof(JobsJoinScenarios.AllCompletedJoinReadsMixedOutcomesAsync) =>
                JobsJoinScenarios.AllCompletedJoinReadsMixedOutcomesAsync,
            nameof(JobsJoinScenarios.StoredGroupRefusesShapeChangesAsync) =>
                JobsJoinScenarios.StoredGroupRefusesShapeChangesAsync,
            nameof(JobsJoinScenarios.CancellingASucceededFanOutCancelsItsGroupAsync) =>
                JobsJoinScenarios.CancellingASucceededFanOutCancelsItsGroupAsync,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
        };

        await run(host.Services, ct);
    }

    /// <summary>
    /// A chain child runs under its root's claim and stays <see cref="JobStatus.Idle"/> until it starts. Its start must
    /// land on that row, so the stored status and the dashboard read <see cref="JobStatus.InProgress"/> while it runs.
    /// </summary>
    [Fact]
    public virtual async Task running_chain_child_records_its_start()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "chain-child-start",
            configureJobs: jobs => jobs.AddModule<ChainChildStartJobsModule>(),
            runBackgroundServices: true,
            cancellationToken: ct
        );
        await JobsChainChildStartScenarios.RunningChildReadsInProgressAsync(host.Services, ct);
    }

    /// <summary>
    /// The node running a chain dies (<c>deadNode = true</c>) or stops renewing (<c>deadNode = false</c>) after the
    /// root succeeded, while the root's untimed child runs. Reclaim gives the child a due time so another node claims
    /// and runs it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task reclaim_lets_another_node_run_an_untimed_chain_child(bool deadNode)
    {
        var ct = AbortToken;
        var prefix = deadNode ? "chain-reclaim-dead" : "chain-reclaim-stalled";
        await using var deadHost = await fixture.StartHostAsync(
            $"{prefix}-a",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        await using var liveHost = await fixture.StartPeerHostAsync(
            $"{prefix}-b",
            waitForStampOwner: true,
            cancellationToken: ct
        );

        var backend = new ChainReclaimBackend<TFixture>(fixture, deadHost, liveHost);
        await (
            deadNode
                ? JobsChainReclaimScenarios.DeadNodeChildRunsOnAnotherNodeAsync(backend, ct)
                : JobsChainReclaimScenarios.StalledChildRunsOnAnotherNodeAsync(backend, ct)
        );
    }

    /// <summary>
    /// A running root ends outside the executor: a dead-node or stalled-lease reclaim, or a graceful stop, applies its
    /// failing or skipping node-death policy. Each untimed child is handed to the run-condition reconcile or skipped.
    /// </summary>
    [Theory]
    [InlineData(ChainRootEndPath.DeadNode, NodeDeathPolicy.MarkFailed)]
    [InlineData(ChainRootEndPath.DeadNode, NodeDeathPolicy.Skip)]
    [InlineData(ChainRootEndPath.StalledLease, NodeDeathPolicy.MarkFailed)]
    [InlineData(ChainRootEndPath.StalledLease, NodeDeathPolicy.Skip)]
    [InlineData(ChainRootEndPath.GracefulStop, NodeDeathPolicy.MarkFailed)]
    [InlineData(ChainRootEndPath.GracefulStop, NodeDeathPolicy.Skip)]
    public virtual async Task root_ended_outside_the_executor_settles_its_untimed_children(
        ChainRootEndPath path,
        NodeDeathPolicy policy
    )
    {
        var ct = AbortToken;
        await using var deadHost = await fixture.StartHostAsync(
            "chain-ended-a",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        await using var liveHost = await fixture.StartPeerHostAsync(
            "chain-ended-b",
            waitForStampOwner: true,
            cancellationToken: ct
        );

        await JobsChainReclaimScenarios.RootEndedOutsideExecutorSettlesUntimedChildrenAsync(
            new ChainReclaimBackend<TFixture>(fixture, deadHost, liveHost),
            path,
            policy,
            ct
        );
    }

    /// <summary>
    /// Idle untimed children of a terminal parent whose claim lapsed (for example after a refused child start while
    /// the owner stayed alive) or was released must be settled by stalled-lease reclaim, while live untimed child
    /// claims and their generation fences remain untouched.
    /// </summary>
    [Theory]
    [InlineData(StrandedUntimedLeasePath.LapsedAfterStartRejected, JobStatus.Succeeded)]
    [InlineData(StrandedUntimedLeasePath.LapsedAfterStartRejected, JobStatus.Failed)]
    [InlineData(StrandedUntimedLeasePath.Released, JobStatus.Succeeded)]
    [InlineData(StrandedUntimedLeasePath.Released, JobStatus.Cancelled)]
    public virtual async Task reclaim_settles_stranded_untimed_children_while_leaving_live_child_claims_intact(
        StrandedUntimedLeasePath leasePath,
        JobStatus parentStatus
    )
    {
        var ct = AbortToken;
        await using var deadHost = await fixture.StartHostAsync(
            "chain-stranded-a",
            waitForStampOwner: true,
            cancellationToken: ct
        );
        await using var liveHost = await fixture.StartPeerHostAsync(
            "chain-stranded-b",
            waitForStampOwner: true,
            cancellationToken: ct
        );

        await JobsChainReclaimScenarios.StrandedUntimedChildrenSettleWhileOwnerStaysAliveAsync(
            new ChainReclaimBackend<TFixture>(fixture, deadHost, liveHost),
            leasePath,
            parentStatus,
            ct
        );
    }

    [Fact]
    public virtual async Task a_repeated_reconcile_leaves_a_released_child_claimable()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "chain-reconcile-repeat",
            waitForStampOwner: true,
            cancellationToken: ct
        );

        // The database clock moves on its own between the statements.
        await JobsChainReclaimScenarios.RepeatedReconcileLeavesAReleasedChildClaimableAsync(
            host.Persistence,
            static () => { },
            ct
        );
    }

    [Fact]
    public virtual async Task reconcile_reports_the_earliest_released_child_of_one_parent_and_of_all_parents()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "chain-reconcile-wake",
            start: false,
            cancellationToken: ct
        );
        var first = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var root = _NewJob("wake-root", scheduledAt: null);
        root.Status = JobStatus.Succeeded;
        var otherRoot = _NewJob("wake-other-root", scheduledAt: null);
        otherRoot.Status = JobStatus.Succeeded;

        // More children than one statement's id list holds, with the earliest added last.
        var children = Enumerable
            .Range(10, 600)
            .Select(i => _NewChild(root.Id, RunCondition.OnSuccess, first.AddHours(i)))
            .Append(_NewChild(root.Id, RunCondition.OnSuccess, first.AddHours(2)));
        var otherChild = _NewChild(otherRoot.Id, RunCondition.OnSuccess, first.AddHours(1));
        await host.Persistence.AddTimeJobsAsync([root, otherRoot, .. children, otherChild], ct);

        (await host.Persistence.ApplyParentTerminalRunConditionsAsync(root.Id, ct))
            .Should()
            .Be(first.AddHours(2), "a parent's pass reports only its own children");
        (await host.Persistence.ApplyParentTerminalRunConditionsAsync(parentId: null, ct))
            .Should()
            .Be(first.AddHours(1), "the all-parents pass reports the earliest of every parent's children");
    }

    /// <summary>
    /// The reconcile reads a terminal parent's timed children more than once. A child whose run condition matched and
    /// that a node claims between those reads must keep its subtree: only a child the parent's end rejects is skipped.
    /// </summary>
    [Fact]
    public virtual async Task reconcile_keeps_the_subtree_of_a_matching_child_claimed_mid_reconcile()
    {
        var ct = AbortToken;
        var armed = false;
        var reads = 0;
        // The reconcile's own reads are the only EF commands that filter on run conditions; the callback runs before
        // the second one, which is where a claim landing mid-reconcile becomes visible. PostgreSQL maps the column in
        // snake case.
        var race = new DbCommandRaceInterceptor(command =>
            armed
            && command.Transaction is not null
            && (
                command.CommandText.Contains("RunCondition", StringComparison.Ordinal)
                || command.CommandText.Contains("run_condition", StringComparison.Ordinal)
            )
            && Interlocked.Increment(ref reads) == 2
        );
        await using var host = await fixture.StartHostAsync(
            "chain-reconcile-race",
            start: false,
            interceptor: race,
            cancellationToken: ct
        );

        // given: a failed root, its past-due on-failure child, and that child's untimed on-success grandchild
        var root = _NewJob("race-root", scheduledAt: null);
        root.Status = JobStatus.Failed;
        // A fixed past time is due on any database clock.
        var child = _NewChild(root.Id, RunCondition.OnFailure, new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var grandchild = _NewChild(child.Id, RunCondition.OnSuccess, scheduledAt: null);
        await host.Persistence.AddTimeJobsAsync([root, child, grandchild], ct);

        // when: a node starts the child while the reconcile runs
        race.Arm(token => _SetStatusAsync(child.Id, JobStatus.InProgress, token));
        armed = true;
        await host.Persistence.ApplyParentTerminalRunConditionsAsync(root.Id, ct);

        // then: the child keeps running and its grandchild still waits for it
        race.Fired.Should().BeTrue("the claim must land between the reconcile's reads");
        (await _ReadNodeAsync(child.Id, ct)).Status.Should().Be(JobStatus.InProgress);
        (await _ReadNodeAsync(grandchild.Id, ct))
            .Status.Should()
            .Be(JobStatus.Idle, "the child matched its run condition, so nothing below it is skipped");
    }

    [Fact]
    public virtual async Task apply_parent_terminal_run_conditions_skips_transaction_when_parent_has_no_timed_children()
    {
        var ct = AbortToken;
        var counter = new _CommandCounterInterceptor();
        await using var host = await fixture.StartHostAsync(
            "chain-childless-probe",
            start: false,
            interceptor: counter,
            cancellationToken: ct
        );

        var root = _NewJob("childless-root", scheduledAt: null);
        root.Status = JobStatus.Succeeded;
        await host.Persistence.AddTimeJobsAsync([root], ct);

        counter.Reset();
        var earliest = await host.Persistence.ApplyParentTerminalRunConditionsAsync(root.Id, ct);

        earliest.Should().BeNull();
        counter.CommandsWithTransaction.Should().Be(0, "a childless parent must not open a reconcile transaction");
        counter.TotalCommands.Should().Be(1, "a childless parent should run only the single non-transactional probe");

        counter.Reset();
        var allParentsEarliest = await host.Persistence.ApplyParentTerminalRunConditionsAsync(parentId: null, ct);

        allParentsEarliest.Should().BeNull();
        counter
            .CommandsWithTransaction.Should()
            .Be(0, "an all-parents pass with no terminal timed children must not open a transaction");
        counter.TotalCommands.Should().Be(1, "an all-parents pass with no candidates should run only the single probe");
    }

    private sealed class _CommandCounterInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _totalCommands;
        private int _commandsWithTransaction;

        public int TotalCommands => Volatile.Read(ref _totalCommands);

        public int CommandsWithTransaction => Volatile.Read(ref _commandsWithTransaction);

        public void Reset()
        {
            Volatile.Write(ref _totalCommands, 0);
            Volatile.Write(ref _commandsWithTransaction, 0);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            _Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object>> ScalarExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object> result,
            CancellationToken cancellationToken = default
        )
        {
            _Record(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            _Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void _Record(System.Data.Common.DbCommand command)
        {
            Interlocked.Increment(ref _totalCommands);
            if (command.Transaction is not null)
            {
                Interlocked.Increment(ref _commandsWithTransaction);
            }
        }
    }

    /// <summary>
    /// A chain persisted while the depth limit was higher, then claimed under a LOWER <c>MaxChainDepth</c> (default 10),
    /// truncates: the claim leases root..depth-10 and leaves deeper nodes Idle rather than erroring (also pinning the
    /// SQL Server recursive-CTE <c>MAXRECURSION</c> boundary).
    /// </summary>
    [Fact]
    public virtual async Task deep_chain_claim_truncates_at_configured_depth_without_erroring()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("depth-truncate", ct);
        const int maxChainDepth = SchedulerOptionsBuilder.DefaultMaxChainDepth; // 10

        var nodes = new List<TimeJobEntity> { _NewJob("d1", new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)) };
        for (var depth = 2; depth <= 13; depth++)
        {
            nodes.Add(_NewChild(nodes[^1].Id, RunCondition.OnSuccess, scheduledAt: null));
        }

        await host.Persistence.AddTimeJobsAsync([.. nodes], ct);

        var candidates = await _PeekRootAsync(host, nodes[0].Id, ct);
        var claimed = await host.Persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct);
        claimed.Should().Contain(x => x.Id == nodes[0].Id, "the claim completes without a MAXRECURSION error");

        var rootRow = await _ReadNodeAsync(nodes[0].Id, ct);
        rootRow.ActiveHolder.Should().NotBeNullOrWhiteSpace();

        for (var depth = 1; depth <= 13; depth++)
        {
            var row = await _ReadNodeAsync(nodes[depth - 1].Id, ct);
            if (depth <= maxChainDepth)
            {
                row.ActiveHolder.Should()
                    .Be(rootRow.ActiveHolder, "node at depth {0} is within the limit and leased", depth);
            }
            else
            {
                row.ActiveHolder.Should().BeNull("node at depth {0} is beyond the limit and left Idle", depth);
                row.Status.Should().Be(JobStatus.Idle);
            }
        }
    }

    // ----- helpers -------------------------------------------------------------------------------------------------

    private static JobWorkflow _BuildFourNodeChain()
    {
        var builder = JobWorkflow.Start(_Payload("root"), scheduledAt: FixedInstants.FarFuture);
        builder.Root.Then(_Payload("child")).Then(_Payload("grandchild"));
        builder.Root.Catch(_Payload("catch"));
        return builder.Build();
    }

    private static async Task<(int Deleted, int SeamCalls)> _DeleteWithConcurrentAppendAsync(
        StartedJobsHost host,
        Guid appendRootId,
        Guid appendParentId,
        string appendDescription,
        Guid[] idsToDelete,
        CancellationToken ct,
        TimeSpan? timeout = null
    )
    {
        var persistence = host.Persistence;
        var manager = host.TimeJobs;
        var treeDeleteProvider = (JobsEfCorePersistenceProvider<JobsDbContext>)persistence;
        var appendStarted = 0;
        var seamCalls = 0;
        treeDeleteProvider.OnTreeDeleteBeforeFirstDelete = async () =>
        {
            Interlocked.Increment(ref seamCalls);
            if (Interlocked.Exchange(ref appendStarted, 1) != 0)
            {
                return;
            }

            await _AppendChildThroughManagerAsync(
                persistence,
                manager,
                appendRootId,
                appendParentId,
                appendDescription,
                ct
            );
        };

        try
        {
            var deleteTask = persistence.RemoveTimeJobsAsync(idsToDelete, ct);
            var deleted = timeout is { } limit ? await deleteTask.WaitAsync(limit, ct) : await deleteTask;
            return (deleted, seamCalls);
        }
        finally
        {
            treeDeleteProvider.OnTreeDeleteBeforeFirstDelete = null;
        }
    }

    private static EfCoreCasJobsClaimStrategy<JobsDbContext> _BuildCas(
        StartedJobsHost host,
        string owner,
        Func<Task>? onFrontierBeforeLease = null
    ) =>
        new(
            host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>(),
            host.Services.GetRequiredService<TimeProvider>(),
            host.Services.GetRequiredService<IGuidGenerator>(),
            new HarnessFixedOwnerIdentity(owner),
            host.Services.GetRequiredService<SchedulerOptionsBuilder>()
        )
        {
            OnFrontierBeforeLease = onFrontierBeforeLease,
        };

    private static CoordinatedFacadeRequest _Payload(string tag) => new(Guid.NewGuid(), tag);

    private static async Task _AppendChildThroughManagerAsync(
        IJobPersistenceProvider persistence,
        ITimeJobManager manager,
        Guid rootId,
        Guid parentId,
        string description,
        CancellationToken ct
    )
    {
        var root = await persistence.GetTimeJobByIdAsync(rootId, ct);
        root.Should().NotBeNull();
        var parent = parentId == rootId ? root! : root!.Children.Single(x => x.Id == parentId);
        parent.Children.Add(_NewAppendedChild(description));

        var update = await manager.UpdateAsync(root, ct);
        update.IsSucceeded.Should().BeTrue("the concurrent append must commit through the public update path");
    }

    private static TimeJobEntity _NewAppendedChild(string description) =>
        new()
        {
            Function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName,
            Request = [],
            Description = description,
            RunCondition = RunCondition.OnSuccess,
        };

    private static TimeJobEntity _NewRawNode(string description, DateTimeOffset? scheduledAt = null) =>
        new()
        {
            Function = JobsCoordinationFixtureExtensions.CoordinatedFacadeFunctionName,
            Request = [],
            Description = description,
            ScheduledAt = scheduledAt,
        };

    private static TimeJobEntity _AddRawChild(TimeJobEntity parent, string description, RunCondition condition)
    {
        var child = _NewRawNode(description);
        child.RunCondition = condition;
        parent.Children.Add(child);
        return child;
    }

    private static async Task<Guid> _AddRawTreeAsync(StartedJobsHost host, TimeJobEntity root, CancellationToken ct)
    {
        var added = await host.TimeJobs.AddAsync(root, ct);
        return added.Id;
    }

    private static TimeJobEntity _NewJob(string function, DateTimeOffset? scheduledAt)
    {
        var now = FixedInstants.LongPast;
        return new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = function,
            Status = JobStatus.Idle,
            ScheduledAt = scheduledAt,
            OnNodeDeath = NodeDeathPolicy.Retry,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static TimeJobEntity _NewChild(Guid parentId, RunCondition condition, DateTimeOffset? scheduledAt)
    {
        var child = _NewJob("child", scheduledAt);
        child.ParentId = parentId;
        child.RunCondition = condition;
        return child;
    }

    private Task _SetStatusAsync(Guid id, JobStatus status, CancellationToken ct, DateTimeOffset? updatedAt = null) =>
        fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"Status\" = @status, \"UpdatedAt\" = @updatedAt WHERE \"Id\" = @id;",
            ct,
            ("@status", status.ToString()),
            ("@updatedAt", updatedAt is { } ts ? (object)ts : FixedInstants.LongPast),
            ("@id", id)
        );

    private static IEnumerable<Guid> _FlattenIds(TimeJobEntity node)
    {
        yield return node.Id;
        foreach (var child in node.Children)
        {
            foreach (var id in _FlattenIds(child))
            {
                yield return id;
            }
        }
    }

    /// <summary>
    /// Waits for the stamp owner, positions the root as the earliest peekable row ahead of the 1-second peek cutoff
    /// (without touching UpdatedAt), peeks the candidate snapshot, and then moves its due time into the past so the
    /// subsequent direct claim accepts it regardless of machine speed.
    /// </summary>
    private async Task<TimeJobEntity[]> _PeekRootAsync(StartedJobsHost host, Guid rootId, CancellationToken ct)
    {
        await JobsCoordinationFixtureExtensions.WaitForStampOwnerAsync(host.Host, ct);

        // Thirty seconds ahead stays strictly earlier than any future siblings (1h / 2099) while never aging out of
        // GetEarliestTimeJobsAsync's 1-second staleness cutoff on a loaded runner.
        (
            await fixture.ExecuteSqlAsync(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(30)} WHERE \"Id\" = @id;",
                ct,
                ("@id", rootId)
            )
        )
            .Should()
            .Be(1, "the root to peek must exist");

        var candidates = (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        if (!Array.Exists(candidates, x => x.Id == rootId))
        {
            throw new InvalidOperationException(
                $"Chain root {rootId} is not a claim candidate after positioning it as the earliest upcoming row."
            );
        }

        // Move ScheduledAt past due without modifying UpdatedAt so the direct claim's due-time check passes even
        // after an arbitrary pause, while the peeked UpdatedAt CAS token stays valid.
        _ = await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"ScheduledAt\" = {fixture.UtcNowOffsetSqlExpression(-10)} WHERE \"Id\" = @id;",
            ct,
            ("@id", rootId)
        );

        return candidates;
    }

    // Claims one due row and leaves the other candidates of the same peek unclaimed.
    private async Task<TimeJobEntity> _ClaimOnlyAsync(StartedJobsHost host, Guid id, CancellationToken ct)
    {
        var candidates = await _PeekRootAsync(host, id, ct);
        var claimed = await host
            .Persistence.QueueTimeJobsAsync(Array.FindAll(candidates, x => x.Id == id), ct)
            .ToArrayAsync(ct);
        return Array.Find(claimed, x => x.Id == id)
            ?? throw new InvalidOperationException($"Row {id} was not claimed.");
    }

    private async Task<TimeJobEntity> _ClaimRootAsync(StartedJobsHost host, Guid rootId, CancellationToken ct)
    {
        var candidates = await _PeekRootAsync(host, rootId, ct);
        var claimed = await host.Persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct);
        return Array.Find(claimed, x => x.Id == rootId)
            ?? throw new InvalidOperationException($"Chain root {rootId} was not claimed.");
    }

    private static async Task _MarkTerminalAsync(
        IJobPersistenceProvider persistence,
        Guid id,
        RowLeaseSnapshot claim,
        JobStatus status,
        CancellationToken ct
    )
    {
        var completion = new JobExecutionState
        {
            FunctionName = "chain",
            JobId = id,
            ClaimOwner = claim.Holder!,
            ClaimGeneration = claim.Generation,
        }.SetProperty(x => x.Status, status);
        (await persistence.UpdateTimeJobAsync(completion, ct))
            .Should()
            .Be(1, "the owning node's terminal write must land on the claimed row");
    }

    private static async Task<TimeJobEntity?> _PollTimedOutUntilClaimedAsync(
        IJobPersistenceProvider persistence,
        Guid childId,
        CancellationToken ct
    )
    {
        var claimed = await Eventually.UntilAsync(
            async token => await persistence.QueueTimedOutTimeJobsAsync(token).ToArrayAsync(token),
            batch => batch.Any(x => x.Id == childId),
            timeout: TimeSpan.FromSeconds(20),
            interval: TimeSpan.FromMilliseconds(250),
            cancellationToken: ct
        );

        return Array.Find(claimed, x => x.Id == childId);
    }

    private sealed record ChainNode(
        JobStatus Status,
        RowLeaseSnapshot Lease,
        DateTimeOffset? ScheduledAt,
        Guid? ParentId,
        RunCondition? RunCondition,
        string? SkippedReason
    )
    {
        public string? ActiveHolder => JobsCoordinationFixtureExtensions.ActiveHolder(Lease);
    }

    private Task<ChainNode> _ReadNodeAsync(Guid id, CancellationToken ct) =>
        fixture.QuerySingleRowAsync(
            $"SELECT \"Status\", {JobsCoordinationFixtureExtensions.LeaseColumnList}, \"ScheduledAt\", \"ParentId\", "
                + $"\"RunCondition\", \"SkippedReason\" FROM {fixture.QualifiedTimeJobsTable} WHERE \"Id\" = @id;",
            static async (reader, innerCt) =>
            {
                var status = Enum.Parse<JobStatus>(reader.GetString(0));
                var lease = await JobsCoordinationFixtureExtensions.ReadLeaseAsync(reader, 1, innerCt);
                var scheduledAt = await reader.IsDBNullAsync(6, innerCt)
                    ? (DateTimeOffset?)null
                    : reader.GetFieldValue<DateTimeOffset>(6);
                var parentId = await reader.IsDBNullAsync(7, innerCt) ? (Guid?)null : reader.GetGuid(7);
                var runCondition = await reader.IsDBNullAsync(8, innerCt)
                    ? (RunCondition?)null
                    : Enum.Parse<RunCondition>(reader.GetString(8));
                var skippedReason = await reader.IsDBNullAsync(9, innerCt) ? null : reader.GetString(9);
                return new ChainNode(status, lease, scheduledAt, parentId, runCondition, skippedReason);
            },
            $"TimeJob {id} not found.",
            ct,
            ("@id", id)
        );

    private Task<List<(Guid Id, RunCondition? Condition)>> _ChildrenAsync(Guid parentId, CancellationToken ct) =>
        fixture.QueryRowsAsync(
            $"SELECT \"Id\", \"RunCondition\" FROM {fixture.QualifiedTimeJobsTable} WHERE \"ParentId\" = @parentId ORDER BY \"RunCondition\";",
            static async (reader, innerCt) =>
                (
                    reader.GetGuid(0),
                    await reader.IsDBNullAsync(1, innerCt)
                        ? (RunCondition?)null
                        : Enum.Parse<RunCondition>(reader.GetString(1))
                ),
            ct,
            ("@parentId", parentId)
        );

    private async Task<JobsGrantedRow> _ForceClaimedAsync(
        Guid id,
        string ownerId,
        DateTimeOffset expiresAt,
        CancellationToken ct,
        bool stampUpdatedAtToExpiry = false
    )
    {
        await _SetStatusAsync(id, JobStatus.InProgress, ct, stampUpdatedAtToExpiry ? expiresAt : null);
        await fixture.OverwriteLeaseAsync(
            fixture.QualifiedTimeJobsTable,
            id,
            new RowLeaseSnapshot(1, RowLeaseState.Active, expiresAt, ownerId, 0),
            ct
        );

        return new JobsGrantedRow(id, 1, expiresAt, 0);
    }
}
