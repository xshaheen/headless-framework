// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// Leases the non-timed idle subtrees beneath already-claimed roots, frontier by frontier, down to the maximum chain
/// depth. The executor runs a claimed chain by in-process recursion and fences every node on its own generation before
/// invoking it, so any path that loads a subtree for execution must lease it here first.
/// </summary>
internal static class JobsSubtreeLeaseWalk
{
    /// <summary>
    /// Leases the non-timed idle descendants of every root and returns, per root, the generation each claimed node
    /// (root included) was granted, so the caller can prune each loaded tree to the claimed set. A node below a
    /// frontier the walk stopped at is never leased and must never execute.
    /// </summary>
    /// <remarks>
    /// The walk advances every root one level at a time, so a depth level costs one discovery read for the whole batch.
    /// The grant stays one statement per root, because its fence and the deadline it copies are tied to that root's own
    /// row. Each descendant draws its own generation and expires with its root.
    /// </remarks>
    /// <param name="session">The session to run on.</param>
    /// <param name="roots">The claimed roots.</param>
    /// <param name="owner">The claim's owner.</param>
    /// <param name="leaseDuration">The claim's lease window.</param>
    /// <param name="maxChainDepth">The deepest root-to-leaf path that runs in one claim.</param>
    /// <param name="onBeforeFirstLease">
    /// Test seam, invoked once between the first discovery and its grant; always <see langword="null" /> in production.
    /// </param>
    /// <param name="sqliteStoreNow">The clock bound for SQLite workflow-deadline gates.</param>
    /// <param name="claimedByRoot">
    /// Filled with each root and every granted descendant as each frontier commits, so an aborted walk can release what
    /// it already granted.
    /// </param>
    /// <param name="cancellationToken">Observed between statements.</param>
    public static async Task<Dictionary<Guid, Dictionary<Guid, long>>> LeaseNonTimedDescendantsAsync(
        JobsSession session,
        IReadOnlyCollection<JobsGrantedRow> roots,
        string owner,
        TimeSpan leaseDuration,
        int maxChainDepth,
        Func<Task>? onBeforeFirstLease = null,
        DateTimeOffset? sqliteStoreNow = null,
        Dictionary<Guid, Dictionary<Guid, long>>? claimedByRoot = null,
        CancellationToken cancellationToken = default
    )
    {
        var tables = session.Tables;
        var table = tables.TimeJobs;
        claimedByRoot ??= [];
        var rootGenerations = new Dictionary<Guid, long>(roots.Count);

        // Each frontier node carries the root whose lease it inherits, so one discovery read serves the batch.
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
            var children = await _DiscoverChildrenAsync(session, parentIds, depth, cancellationToken)
                .ConfigureAwait(false);

            if (children.Count == 0)
            {
                break;
            }

            var childIdsByRoot = new Dictionary<Guid, List<Guid>>();

            foreach (var (childId, parentId) in children)
            {
                foreach (var rootId in rootsByParent[parentId])
                {
                    if (!childIdsByRoot.TryGetValue(rootId, out var bucket))
                    {
                        bucket = [];
                        childIdsByRoot[rootId] = bucket;
                    }

                    bucket.Add(childId);
                }
            }

            if (!seamFired && onBeforeFirstLease is not null)
            {
                seamFired = true;
                await onBeforeFirstLease().ConfigureAwait(false);
            }

            var next = new List<(Guid NodeId, Guid RootId)>(children.Count);

            foreach (var (rootId, childIds) in childIdsByRoot)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // The statement re-asserts every eligibility arm on the updated row rather than trusting discovery: a
                // child rescheduled, re-parented, or started since must not be claimed as an in-tree continuation. The
                // root fence refuses the whole level once the walk outlived the root's lease or another attempt took
                // the root, so a stale walk never splits a tree between two claims.
                var condition =
                    $"{table.Status} = {JobsEnumText<JobStatus>.Literal(JobStatus.Idle)}"
                    + $" AND {table.ScheduledAt} IS NULL"
                    + $" AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'"
                    + $" AND {session.Dialect.InList(table.ParentId, "JobsWalkParentIds", SqlColumnType.Guid)}"
                    + $" AND {JobsLeaseGrant.CurrentFence(table, "jobs_root", "@JobsWalkRootId", "@JobsWalkRootGeneration")}"
                    + " "
                    + WorkflowDeadlineGateSql.Build(
                        tables,
                        nowExpression: sqliteStoreNow is null ? null : "@JobsWalkStoreNow"
                    );
                var rootDeadline = JobsLeaseGrant.StoredDeadline(table, "jobs_deadline", "@JobsWalkRootId");

                var granted = await JobsLeaseGrant
                    .GrantAsync(
                        session,
                        table,
                        childIds,
                        condition,
                        rootDeadline,
                        leaseDuration,
                        owner,
                        // A re-acquired root's children may still carry this owner's earlier grant; the root fence is
                        // what keeps a foreign claim out of the tree.
                        reclaimOwn: true,
                        // A root handed back unstarted, or for a retry, leaves its children under the earlier claim's
                        // lease. That lease expires before this claim's, so it is taken over with the root. A stale
                        // walk racing a newer claim of the same tree meets a child lease that outlives the root
                        // deadline its own snapshot reads, and refuses it.
                        supersededBefore: JobsLeaseGrant.StoredDeadline(table, "jobs_superseded", "@JobsWalkRootId"),
                        $"{table.UpdatedAt} = {SqlDialectTokens.Now}",
                        command =>
                        {
                            command
                                .Guid("JobsWalkRootId", rootId)
                                .Int64("JobsWalkRootGeneration", rootGenerations[rootId])
                                .Ids("JobsWalkParentIds", parentIdsByRoot[rootId]);

                            if (sqliteStoreNow is { } storeNow)
                            {
                                command.Instant("JobsWalkStoreNow", storeNow);
                            }
                        },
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
    /// Slides the lease of the non-timed idle descendants <paramref name="owner" /> still holds beneath
    /// <paramref name="node" /> to that node's stored deadline. Called after a renewal of the node landed.
    /// </summary>
    /// <remarks>
    /// A chain's continuations wait idle under the claim until the node before them ends. Renewal slides only the
    /// running row, so without this a node that runs longer than one lease leaves its descendants' leases expired. Each
    /// statement is fenced on the node's generation still being current, and only a live lease of the same holder
    /// slides. A timed descendant is claimed on its own and is never slid.
    /// </remarks>
    public static async Task SlideClaimedDescendantsAsync(
        JobsSession session,
        FencedRow<Guid> node,
        string owner,
        int maxChainDepth,
        CancellationToken cancellationToken
    )
    {
        var tables = session.Tables;
        var table = tables.TimeJobs;
        var dialect = session.Dialect;
        var idle = JobsEnumText<JobStatus>.Literal(JobStatus.Idle);
        var deadline = JobsLeaseGrant.StoredDeadline(table, "jobs_deadline", "@JobsNodeId");
        List<Guid> frontier = [node.Key];

        for (var depth = 1; frontier.Count != 0 && depth < maxChainDepth; depth++)
        {
            var rootNotWait =
                depth == 1
                    ? $" AND EXISTS (SELECT 1 FROM {table.Sql} AS jobs_root_fn WHERE jobs_root_fn.{table.Id} = @JobsNodeId AND jobs_root_fn.{table.Function} <> '{JobContract.WorkflowWaitFunction}')"
                    : string.Empty;
            var where =
                $"{dialect.InList(table.ParentId, "JobsParentIds", SqlColumnType.Guid)}"
                + $" AND {table.Status} = {idle}"
                + $" AND {table.ScheduledAt} IS NULL"
                + $" AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'"
                + rootNotWait
                + $" AND {JobsLeaseGrant.HeldLive(table, "@JobsHolder")}"
                + $" AND {JobsLeaseGrant.CurrentFence(table, "jobs_node", "@JobsNodeId", "@JobsNodeGeneration")}";
            var sql = tables.IsSqlServer
                ? $"UPDATE job SET {table.LeaseExpiresAt} = {deadline} OUTPUT inserted.{table.Id} FROM {table.Sql} AS job {JobsSqlHints.Seek(tables, table.ParentIdIndex)} WHERE {where};"
                : $"UPDATE {table.Sql} SET {table.LeaseExpiresAt} = {deadline} WHERE {where} RETURNING {table.Id};";

            // The slide writes the expiry alone, so it does not stamp the change marker.
            await using var command = session.Command(sql);
            command
                .Guid("JobsNodeId", node.Key)
                .Int64("JobsNodeGeneration", node.Generation)
                .Text("JobsHolder", owner, JobsColumnLengths.OwnerId)
                .Ids("JobsParentIds", frontier);

            frontier = await command
                .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<List<(Guid ChildId, Guid ParentId)>> _DiscoverChildrenAsync(
        JobsSession session,
        Guid[] parentIds,
        int depth,
        CancellationToken cancellationToken
    )
    {
        var tables = session.Tables;
        var table = tables.TimeJobs;
        // Claiming a due workflow wait root runs only the timeout handler; never pre-lease its catch or success
        // descendants under the timeout worker's lease.
        var parentJoin =
            depth == 1
                ? $"INNER JOIN {table.Sql} AS parent {JobsSqlHints.Seek(tables, table.PrimaryKey)} ON parent.{table.Id} = child.{table.ParentId} AND parent.{table.Function} <> '{JobContract.WorkflowWaitFunction}'"
                : string.Empty;

        // No "parent is not null" test: SQL Server satisfies the forced seek with that test alone, and then reads every
        // child in the table instead of these parents' children. Discovery runs under the roots' leases, so a read that
        // waits for rows of another tree would spend them.
        var sql = $"""
            SELECT child.{table.Id}, child.{table.ParentId}
            FROM {table.Sql} AS child {JobsSqlHints.Seek(tables, table.ParentIdIndex)}
            {parentJoin}
            WHERE {session.Dialect.InList($"child.{table.ParentId}", "JobsParentIds", SqlColumnType.Guid)}
              AND child.{table.Status} = {JobsEnumText<JobStatus>.Literal(JobStatus.Idle)}
              AND child.{table.ScheduledAt} IS NULL
              AND child.{table.Function} <> '{JobContract.WorkflowWaitFunction}';
            """;

        await using var command = session.Command(sql);
        command.Ids("JobsParentIds", parentIds);

        return await command
            .ReadAsync(static reader => (reader.GetGuid(0), reader.GetGuid(1)), cancellationToken)
            .ConfigureAwait(false);
    }
}
