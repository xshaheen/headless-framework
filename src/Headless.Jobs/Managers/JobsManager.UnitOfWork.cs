// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Runtime.ExceptionServices;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Internal;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.Managers;

// Unit-of-work routing for atomic enqueue: capture of the caller-supplied IUnitOfWork?, the guarantee-matrix
// fail-loud checks, the synchronous OnCompleted callback that hands post-commit work to the hosted worker, and
// the signal kinds it hands over. The main JobsManager partial holds the add-job flow that routes through this seam.
// The core takes IUnitOfWork? as an explicit argument — it never resolves an ambient coordinator itself.
internal sealed partial class JobsManager<TTimeJob, TCronJob>
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    private const string _ReplayPreventedReason =
        "A job scheduled through unit.Jobs joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (BeginAsync or RunAsync) to keep the save replayable.";

    // Captured unit of work + live relational resource for one coordinated enqueue.
    private readonly record struct CoordinatedJobContext(
        IUnitOfWork UnitOfWork,
        CapturedRelationalResource Relational,
        ICoordinatedJobWriter<TTimeJob, TCronJob> Writer,
        CoordinatedContextValidation Validation
    );

    // Routing decision. The receiver decides enlistment: the autonomous facade passes no unit and takes the
    // direct path, which owns its own atomicity; the bound facade behind unit.Jobs passes its unit and must
    // enlist — a unit with no joinable relational resource, or an incompatible or dead one, throws rather than
    // degrading to a standalone row.
    private CoordinatedJobContext? _TryCaptureCoordinatedContext(
        IUnitOfWork? unitOfWork,
        string function,
        CoordinatedContextValidation validation
    )
    {
        if (unitOfWork is null)
        {
            return null;
        }

        if (unitOfWork is not { State: UnitOfWorkState.Active, Resource: IRelationalUnitOfWorkResource relational })
        {
            throw new InvalidOperationException(
                $"Scheduling '{function}' through unit.Jobs requires the unit of work to carry a live relational "
                    + "resource for the job store, but this one has none. Begin the unit of work on the job store's "
                    + "database (BeginAsync(db) or RunAsync(db, …)), or schedule through an injected scheduler for an "
                    + "autonomous write."
            );
        }

        // Resolve the writer here — still synchronous, before the caller's first await — so a relational unit of
        // work wired to a non-coordinated provider fails loud at capture rather than mid-write.
        var writer = _RequireCoordinatedWriter();
        var captured = new CapturedRelationalResource(relational);
        writer.ValidateContext(captured, validation);
        return new CoordinatedJobContext(unitOfWork, captured, writer, validation);
    }

    // A plain State == Active re-validation before the write: there is no ambient coordinator to drift from; the
    // only failure mode left is the unit having completed under the caller (racing CompleteAsync elsewhere).
    private static void _PrepareCoordinatedWrite(CoordinatedJobContext context)
    {
        if (context.UnitOfWork.State != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException(
                "The active unit of work is no longer active; the job row cannot be enlisted atomically."
            );
        }

        context.Relational.Validate();
        context.Writer.ValidateContext(context.Relational, context.Validation);

        // Jobs writes use a separate context, so a replay cannot restore them from the retained tracker; they have
        // to be re-run. Replay re-runs the block that owns the unit: an owned unit (BeginAsync / RunAsync) is the
        // caller's block, which schedules again, so it stays replayable. An observed unit belongs to someone
        // else's commit edge — the EF save pipeline enlisting its own save — which replays without re-running the
        // domain-event handler that scheduled, so that write must end replay before it lands. A handler scheduling
        // during the caller's own SaveChanges is the save pipeline's case: it ends replay once that save clears
        // the events a replayed block would need to re-dispatch.
        if (!context.Relational.IsOwned)
        {
            context.UnitOfWork.PreventRetry(_ReplayPreventedReason);
        }
    }

    // Defensive snapshot mirroring the pre-existing capture: re-validates connection/transaction identity and
    // liveness before every write, and throws the shared "incompatible resource" remedy when the caller's resource
    // no longer matches what was captured (closed connection, replaced transaction).
    private sealed class CapturedRelationalResource : IRelationalUnitOfWorkResource
    {
        private readonly IRelationalUnitOfWorkResource _original;
        public DbConnection Connection { get; }
        public DbTransaction Transaction { get; }
        public bool IsOwned => _original.IsOwned;
        public bool IsTransactionCompleted => _original.IsTransactionCompleted;

        public CapturedRelationalResource(IRelationalUnitOfWorkResource original)
        {
            _original = original;
            Connection = original.Connection;
            Transaction = original.Transaction;
            Validate();
        }

        public void Validate()
        {
            if (
                !ReferenceEquals(_original.Connection, Connection)
                || !ReferenceEquals(_original.Transaction, Transaction)
                || Connection.State != ConnectionState.Open
                || !ReferenceEquals(Transaction.Connection, Connection)
                || IsTransactionCompleted
            )
            {
                throw new InvalidOperationException(
                    "The active unit of work's transaction belongs to another database or is no longer live "
                        + "(closed, completed, or changed), so the Jobs write cannot enlist. Use the same database, "
                        + "or schedule through an injected scheduler for an autonomous write."
                );
            }
        }

        public ValueTask CommitAsync(CancellationToken cancellationToken) => _original.CommitAsync(cancellationToken);

        public ValueTask RollbackAsync(CancellationToken cancellationToken) =>
            _original.RollbackAsync(cancellationToken);
    }

    private ICoordinatedJobWriter<TTimeJob, TCronJob> _RequireCoordinatedWriter()
    {
        if (persistenceProvider is ICoordinatedJobWriter<TTimeJob, TCronJob> writer)
        {
            return writer;
        }

        // A joinable relational unit of work is active, but the configured provider cannot write inside it (e.g.
        // the in-memory provider). This is a mis-wire, not a fallback — fail loud rather than insert non-atomically.
        throw new InvalidOperationException(
            "An active unit of work has a joinable relational resource but the configured job persistence provider "
                + "does not support coordinated writes. The coordinated-enqueue path requires the EF Core "
                + "operational store (UseEntityFramework)."
        );
    }

    // Registers a coordinated write's post-commit signal. The callback is synchronous: it hands the worker a signal
    // and returns, so dispatch, scheduler restart, and dashboard notification never run on the caller's commit. The
    // row is already durable when the worker runs them, so a dropped or failed signal cannot roll the commit back —
    // the scheduler's polling sweep is the recovery path.
    private void _SignalOnCommit(IUnitOfWork unitOfWork, JobsPostCommitSignal signal)
    {
        // The IDisposable unsubscribe handle is intentionally discarded (as in MessageOutboxBuffer): once the row is
        // written the signal must fire unconditionally on commit, so there is nothing to cancel.
        unitOfWork.OnCompleted(() =>
        {
            _postCommitSignals.TrySignal(signal);

            return ValueTask.CompletedTask;
        });
    }

    // Registers a coordinated write's post-commit signal, preceded by the re-stamp of the rows it wrote. The rows were
    // stamped inside the caller's transaction, possibly long before it committed, so another node's change read may
    // already have passed that stamp; the re-stamp moves them to the current end of the change stream. The re-stamp
    // rides inside the commit's one signal rather than beside it, so a commit still costs one slot of the bounded
    // channel and is dropped, logged, and recovered as one unit. A re-stamp the worker drops or a process that stops
    // before it runs leaves the rows visible to a refetch, not to a change read.
    private void _SignalOnCommit(
        CoordinatedJobContext context,
        JobsPostCommitSignal signal,
        JobChangeKind kind,
        Guid[] ids,
        Guid? workflowInstanceId = null
    )
    {
        _SignalOnCommit(
            context.UnitOfWork,
            new ChangeMarkerRestampSignal(context.Writer, kind, ids, signal, workflowInstanceId)
        );
    }

    // A coordinated time-job write inserts each entity with its whole chain, so every node of the tree is re-stamped.
    private static Guid[] _WrittenTimeJobIds(IEnumerable<TTimeJob> entities)
    {
        var ids = new List<Guid>();
        var pending = new Stack<TTimeJob>(entities);

        while (pending.TryPop(out var job))
        {
            ids.Add(job.Id);

            foreach (var child in job.Children)
            {
                pending.Push(child);
            }
        }

        return [.. ids];
    }

    // Re-stamps first, so a change read the inner signal's notification triggers already sees the rows at the end of the
    // stream. A failed re-stamp never withholds the dispatch and scheduler wake: the inner side effects still run, and
    // the re-stamp failure is rethrown afterwards for the worker to log against the job scope.
    private sealed record ChangeMarkerRestampSignal(
        ICoordinatedJobWriter<TTimeJob, TCronJob> Writer,
        JobChangeKind Kind,
        Guid[] Ids,
        JobsPostCommitSignal Inner,
        Guid? WorkflowInstanceId = null
    ) : JobsPostCommitSignal(Inner.JobScope)
    {
        // Only plain time-job writes share a pass: every other kind also does work the pass does not know.
        public override int SharedRows =>
            WorkflowInstanceId is null && Inner is TimeJobsCommittedSignal ? Ids.Length : 0;

        public override async Task RunSharedPassAsync(
            IReadOnlyList<JobsPostCommitSignal> signals,
            DateTimeOffset now,
            Action<Guid> started,
            CancellationToken cancellationToken
        )
        {
            var writes = signals.Cast<ChangeMarkerRestampSignal>().ToArray();
            var committed = writes.Select(write => (TimeJobsCommittedSignal)write.Inner).ToArray();

            await Writer
                .RestampChangesAsync(Kind, [.. writes.SelectMany(write => write.Ids)], cancellationToken)
                .ConfigureAwait(false);

            await committed[0]
                .Manager._StartDueTogetherAsync(
                    committed.SelectMany(write => write.Jobs),
                    now,
                    started,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        public override async Task RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            // The pass re-stamps every row it covers before it starts the first job.
            if (StartedTogether is not null)
            {
                Inner.StartedTogether = StartedTogether;
                await Inner.RunAsync(now, cancellationToken).ConfigureAwait(false);

                return;
            }

            ExceptionDispatchInfo? restampFailure = null;

            try
            {
                await Writer.RestampChangesAsync(Kind, Ids, cancellationToken).ConfigureAwait(false);
                if (WorkflowInstanceId is { } workflowId)
                {
                    await Writer
                        .RestampWorkflowInstanceChangeAsync(workflowId, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                restampFailure = ExceptionDispatchInfo.Capture(e);
            }

            await Inner.RunAsync(now, cancellationToken).ConfigureAwait(false);
            restampFailure?.Throw();
        }
    }

    // Signal kinds. Each carries what the worker needs to run the existing side-effect methods against rows that are
    // already committed; the worker supplies the clock read at processing time.

    // The due decision runs when the worker picks the signal up, not at enqueue: a commit can land long after the
    // write, and a job that became due meanwhile must be acquired now rather than scheduled. A relative root is judged
    // by the monotonic time elapsed since its write returned, an absolute one against the worker's clock.
    private sealed record TimeJobsCommittedSignal(JobsManager<TTimeJob, TCronJob> Manager, TimeJobDue[] Jobs)
        : JobsPostCommitSignal(Jobs is [var single] ? single.Id.ToString() : $"time batch ({Jobs.Length})")
    {
        public override async Task RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            await Manager
                ._RunTimeJobSideEffectsAsync(
                    Jobs,
                    now,
                    claimCancellationToken: cancellationToken,
                    dispatchCancellationToken: cancellationToken,
                    startedTogether: StartedTogether
                )
                .ConfigureAwait(false);

            await Manager._NotifyTimeJobsAddedAsync(Jobs).ConfigureAwait(false);
        }
    }

    private sealed record CronJobsCommittedSignal(
        JobsManager<TTimeJob, TCronJob> Manager,
        ICoordinatedJobWriter<TTimeJob, TCronJob> Writer,
        TCronJob[] Entities,
        DateTimeOffset? PersistedEarliestNextDueAt,
        string Scope
    ) : JobsPostCommitSignal(Scope)
    {
        public override Task RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            return Manager._RunCommittedCronJobsSideEffectsAsync(
                Writer,
                Entities,
                PersistedEarliestNextDueAt,
                Scope,
                cancellationToken
            );
        }
    }

    // Cron side effects after commit. The cache invalidation runs here, off the commit path, like every other side
    // effect: the cache is not the source of truth for any claim or poll (its only reader is the fingerprint sweep's
    // zone set, which tolerates a stale entry), so a dropped or abandoned invalidation costs at most the entry's
    // expiry, while an inline one would let a stalled cache hold the caller's commit.
    private async Task _RunCommittedCronJobsSideEffectsAsync(
        ICoordinatedJobWriter<TTimeJob, TCronJob> writer,
        TCronJob[] entities,
        DateTimeOffset? persistedEarliestNextDueAt,
        string jobScope,
        CancellationToken cancellationToken
    )
    {
        if (entities.Length == 0)
        {
            return;
        }

        // The store-anchored position the write persisted. Recomputing it here from this node's clock would arm the
        // wake against a projection the row does not carry. Armed before the cache call so a stalled cache cannot
        // delay the wake.
        _jobsHostScheduler.RestartIfNeeded(persistedEarliestNextDueAt);

        try
        {
            await writer.InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // A failed invalidation leaves a stale entry that expires on its own; the notification still runs.
            Log.CronCacheInvalidationFailed(_logger, jobScope, e);
        }

        foreach (var entity in entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await notificationHubSender.AddCronJobNotifyAsync(entity).ConfigureAwait(false);
        }
    }

    private sealed record ScheduleChangedSignal(JobsManager<TTimeJob, TCronJob> Manager, string RunId)
        : JobsPostCommitSignal(RunId)
    {
        public override Task RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            Manager._jobsHostScheduler.Restart();

            return Task.CompletedTask;
        }
    }

    private static partial class Log
    {
        [LoggerMessage(
            3226,
            LogLevel.Warning,
            "Cron-expressions cache invalidation failed after committing {JobScope}. The definition row is committed; "
                + "the cache entry is stale until it expires or the next definition write invalidates it."
        )]
        internal static partial void CronCacheInvalidationFailed(ILogger logger, string jobScope, Exception exception);
    }
}
