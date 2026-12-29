// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Fencing;
using Headless.Sql;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Leases the non-timed idle subtrees beneath ALREADY-CLAIMED roots, frontier by frontier, down to
/// <c>MaxChainDepth</c>. Shared by the two relational claim paths that must pre-lease a chain — the scheduled tree
/// claim (<c>EfCoreCasJobsClaimStrategy</c>) and the immediate-dispatch acquire
/// (<c>BasePersistenceProvider.AcquireImmediateTimeJobsAsync</c>) — because the executor runs a claimed chain by
/// in-process recursion and fences EVERY node on its own generation before invoking it. A hydrated-but-unleased
/// descendant therefore fails that fence and is stranded <c>Idle</c>, so any path that hydrates a subtree for
/// execution must lease it here first.
/// </summary>
internal static class JobsSubtreeLeaseWalk
{
    /// <summary>
    /// Leases the non-timed idle descendants of every root in <paramref name="roots"/> and returns, PER ROOT, the
    /// generation each claimed node (root included) was granted, so the caller can prune each hydrated tree to the
    /// claimed set and fence every node's writes on its own token — a node below a frontier the walk stopped at is
    /// never leased and must never execute.
    /// </summary>
    /// <remarks>
    /// The walk advances every root one level at a time, so a depth level costs one discovery SELECT for the whole
    /// batch. The grant stays one statement per root: its fence and the deadline it copies are tied to that root's
    /// own row, and roots claimed together carry distinct deadlines. Each descendant draws its own generation, so one
    /// child's token can never fence a sibling, and expires with its root.
    /// </remarks>
    /// <param name="onBeforeFirstLease">
    /// TEST SEAM. Invoked exactly once — after the first frontier's children are discovered but before their grant —
    /// so a test can deterministically invalidate the root's lease and drive the fence. Always
    /// <see langword="null"/> in production.
    /// </param>
    /// <param name="sqliteStoreNow">The host clock bound for SQLite workflow-deadline gates.</param>
    /// <param name="claimedByRoot">
    /// Optional caller-owned accumulator populated with each root and every granted descendant generation as each
    /// frontier commits, so an aborted walk can release already-granted descendants.
    /// </param>
    /// <param name="cancellationToken">Token observed between frontier statements.</param>
    public static async Task<Dictionary<Guid, Dictionary<Guid, long>>> LeaseNonTimedDescendantsAsync<TTimeJob>(
        DbContext context,
        IReadOnlyCollection<JobsGrantedRow> roots,
        string owner,
        TimeSpan leaseDuration,
        int maxChainDepth,
        Func<Task>? onBeforeFirstLease = null,
        DateTimeOffset? sqliteStoreNow = null,
        Dictionary<Guid, Dictionary<Guid, long>>? claimedByRoot = null,
        CancellationToken cancellationToken = default
    )
        where TTimeJob : TimeJobEntity<TTimeJob>, new()
    {
        var table = JobsLeaseRows.TimeJobs<TTimeJob>(context);
        var columns = JobsLeaseGrant.Columns<TTimeJob>(context);
        var indexes = JobsRowSet.For<TTimeJob>(context);
        // Discovery runs after the roots' leases are granted, so a read that waits for rows of another tree spends those
        // leases while it waits.
        var jobsByParent = JobsSqlDialects.Seeking<TTimeJob>(
            context,
            columns.Table,
            indexes.Index(nameof(TimeJobEntity.ParentId))
        );
        var jobsById = JobsSqlDialects.Seeking<TTimeJob>(context, columns.Table, indexes.KeyIndex);
        claimedByRoot ??= [];
        var rootGenerations = new Dictionary<Guid, long>(roots.Count);

        // Each frontier node carries the root whose lease it inherits, so one discovery SELECT serves the batch.
        var frontier = new List<(Guid NodeId, Guid RootId)>(roots.Count);

        foreach (var root in roots)
        {
            if (!claimedByRoot.TryGetValue(root.Id, out var claimedNodes))
            {
                claimedNodes = [];
                claimedByRoot[root.Id] = claimedNodes;
            }

            claimedNodes[root.Id] = root.Generation;
            rootGenerations[root.Id] = root.Generation;
            frontier.Add((root.Id, root.Id));
        }

        var seamFired = false;

        for (var depth = 1; frontier.Count != 0 && depth < maxChainDepth; depth++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rootsByParent = frontier.ToLookup(x => x.NodeId, x => x.RootId);
            var parentIdsByRoot = frontier
                .GroupBy(x => x.RootId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.NodeId).Distinct().ToArray());
            var parentIds = rootsByParent.Select(g => g.Key).ToArray();

            // No separate "ParentId is not null" test: SQL Server satisfies the forced seek with that test alone, and then
            // reads every child in the table instead of these parents' children.
            var childrenQuery = jobsByParent.Where(x =>
                ((IEnumerable<Guid>)parentIds).Contains(x.ParentId!.Value)
                && x.Status == JobStatus.Idle
                && x.ScheduledAt == null
                && x.Function != JobContract.WorkflowWaitFunction
            );

            // Claiming a due workflow wait root runs only the timeout handler; never pre-lease its Catch or
            // OnSuccess descendants under the timeout worker's lease.
            if (depth == 1)
            {
                // Joined by hand because a navigation reads its table without the seek hint.
                childrenQuery = childrenQuery
                    .Join(jobsById, x => x.ParentId, x => x.Id, (child, parent) => new { child, parent })
                    .Where(x => x.parent.Function != JobContract.WorkflowWaitFunction)
                    .Select(x => x.child);
            }

            var children = await context
                .RunStatementAsync(
                    ct => childrenQuery.Select(x => new { x.Id, x.ParentId }).ToArrayAsync(ct),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (children.Length == 0)
            {
                break;
            }

            var childIdsByRoot = new Dictionary<Guid, List<Guid>>();

            foreach (var child in children)
            {
                foreach (var rootId in rootsByParent[child.ParentId!.Value])
                {
                    if (!childIdsByRoot.TryGetValue(rootId, out var bucket))
                    {
                        bucket = [];
                        childIdsByRoot[rootId] = bucket;
                    }

                    bucket.Add(child.Id);
                }
            }

            if (!seamFired && onBeforeFirstLease is not null)
            {
                seamFired = true;
                await onBeforeFirstLease().ConfigureAwait(false);
            }

            var next = new List<(Guid NodeId, Guid RootId)>(children.Length);

            foreach (var (rootId, childIds) in childIdsByRoot)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // The statement re-asserts every eligibility arm on the updated row rather than trusting discovery: a
                // child rescheduled, re-parented, or started since must not be claimed as an in-tree continuation. The
                // root fence refuses the whole level once the walk outlived the root's lease or another attempt took
                // the root, so a stale walk never splits a tree between two claims.
                var set = JobsRowSet.For<TTimeJob>(context);
                var status = set.Column(nameof(TimeJobEntity.Status));
                var rootParameter = set.Parameter(nameof(TimeJobEntity.Id), rootId);
                var generationParameter = set.LeaseParameter(
                    nameof(Headless.Fencing.RowLeaseSnapshot.Generation),
                    rootGenerations[rootId]
                );
                var condition =
                    $"{status} = {set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Idle)}"
                    + $" AND {set.Column(nameof(TimeJobEntity.ScheduledAt))} IS NULL"
                    + $" AND {set.Column(nameof(TimeJobEntity.Function))} <> {set.Parameter(nameof(TimeJobEntity.Function), JobContract.WorkflowWaitFunction)}"
                    + $" AND {set.InIds(nameof(TimeJobEntity.ParentId), parentIdsByRoot[rootId])}"
                    + $" AND {JobsLeaseGrant.CurrentFence(columns, "jobs_root", rootParameter, generationParameter)}";
                if (WorkflowDeadlineGateSql.BuildForRowSet(set, context, sqliteStoreNow) is { } deadlineGate)
                {
                    condition += $" AND {deadlineGate}";
                }
                set.DatabaseNow(nameof(TimeJobEntity.UpdatedAt));

                var granted = await JobsLeaseGrant
                    .GrantAsync<TTimeJob>(
                        table,
                        context,
                        set,
                        childIds,
                        condition,
                        JobsLeaseGrant.StoredDeadline(columns, "jobs_deadline", rootParameter),
                        leaseDuration,
                        owner,
                        // A re-acquired root's children may still carry this owner's earlier grant; the root fence is
                        // what keeps a foreign claim out of the tree.
                        reclaimOwn: true,
                        // A root handed back unstarted, or for a retry, leaves its children under the earlier claim's
                        // lease. That lease expires before this claim's, which came later, so it is taken over with the
                        // root. A stale walk racing a newer claim of the same tree meets a child lease that outlives
                        // the root deadline its own snapshot reads, and refuses it.
                        supersededBefore: JobsLeaseGrant.StoredDeadline(columns, "jobs_superseded", rootParameter),
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);

                foreach (var row in granted)
                {
                    claimedByRoot[rootId][row.Id] = row.Generation;
                    next.Add((row.Id, rootId));
                }
            }

            frontier = next;
        }

        return claimedByRoot;
    }

    /// <summary>
    /// Slides the lease of the non-timed idle descendants <paramref name="owner"/> still holds beneath
    /// <paramref name="node"/>, frontier by frontier down to <c>MaxChainDepth</c>, to <paramref name="node"/>'s own
    /// stored deadline. Called after a renewal of <paramref name="node"/> landed.
    /// </summary>
    /// <remarks>
    /// A chain's continuations wait <c>Idle</c> under the claim, with the deadline of the node that runs before them,
    /// until that node ends. Renewal slides only the running row, so without this a node that runs longer than one
    /// lease leaves its descendants' leases expired, and their start or skip is refused once it ends. Each statement is
    /// fenced on <paramref name="node"/>'s generation still being current, so a renewal that lost the race to a reclaim
    /// slides nothing, and only a live lease of the same holder slides, so a descendant another claim took is left
    /// alone. A timed descendant is claimed on its own and is never slid.
    /// </remarks>
    public static async Task SlideClaimedDescendantsAsync<TTimeJob>(
        DbContext context,
        FencedRow<Guid> node,
        string owner,
        int maxChainDepth,
        CancellationToken cancellationToken
    )
        where TTimeJob : TimeJobEntity<TTimeJob>, new()
    {
        var table = JobsLeaseRows.TimeJobs<TTimeJob>(context);
        var columns = JobsLeaseGrant.Columns<TTimeJob>(context);
        var dialect = table.Dialect;
        var connection = JobsLeaseRows.Connection(context);
        var openedHere = connection.State != ConnectionState.Open;

        if (openedHere)
        {
            await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            List<Guid> frontier = [node.Key];

            for (var depth = 1; frontier.Count != 0 && depth < maxChainDepth; depth++)
            {
                var set = JobsRowSet.For<TTimeJob>(context);
                var nodeParameter = set.Parameter(nameof(TimeJobEntity.Id), node.Key);
                var generationParameter = set.LeaseParameter(nameof(RowLeaseSnapshot.Generation), node.Generation);
                var holderParameter = set.LeaseParameter(nameof(RowLeaseSnapshot.Holder), owner);
                var rootNotWait =
                    depth == 1
                        ? $" AND EXISTS (SELECT 1 FROM {columns.Table} AS jobs_root_fn WHERE jobs_root_fn.{columns.Id} = {nodeParameter} AND jobs_root_fn.{set.Column(nameof(TimeJobEntity.Function))} <> {set.Parameter(nameof(TimeJobEntity.Function), JobContract.WorkflowWaitFunction)})"
                        : string.Empty;
                var where =
                    $"{set.InIds(nameof(TimeJobEntity.ParentId), frontier)}"
                    + $" AND {set.Column(nameof(TimeJobEntity.Status))} = {set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Idle)}"
                    + $" AND {set.Column(nameof(TimeJobEntity.ScheduledAt))} IS NULL"
                    + $" AND {set.Column(nameof(TimeJobEntity.Function))} <> {set.Parameter(nameof(TimeJobEntity.Function), JobContract.WorkflowWaitFunction)}"
                    + rootNotWait
                    + $" AND {JobsLeaseGrant.HeldLive(columns, holderParameter)}"
                    + $" AND {JobsLeaseGrant.CurrentFence(columns, "jobs_node", nodeParameter, generationParameter)}";
                var deadline = JobsLeaseGrant.StoredDeadline(columns, "jobs_deadline", nodeParameter);
                // SQL Server takes an index hint on a FROM source only, never on the UPDATE target itself.
                var byParent = JobsSqlDialects.SqlServerSeekHint(set.Index(nameof(TimeJobEntity.ParentId)));
                var sql = JobsSqlDialects.UsesReturning(context)
                    ? $"UPDATE {columns.Table} SET {columns.ExpiresAt} = {deadline} WHERE {where} RETURNING {columns.Id};"
                    : $"UPDATE job SET {columns.ExpiresAt} = {deadline} OUTPUT inserted.{columns.Id} FROM {columns.Table} AS job {byParent} WHERE {where};";

                frontier = await JobsLeaseStatement
                    .ExecuteAsync(
                        context,
                        dialect,
                        sql,
                        // Only the bindings: the slide writes the expiry alone, so it does not stamp the change marker.
                        command => set.ToWrite().Bind?.Invoke(command),
                        static async (reader, ct) =>
                        {
                            var slid = new List<Guid>();

                            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                            {
                                slid.Add(await reader.GetFieldValueAsync<Guid>(0, ct).ConfigureAwait(false));
                            }

                            return slid;
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (openedHere)
            {
                await context.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }
}
