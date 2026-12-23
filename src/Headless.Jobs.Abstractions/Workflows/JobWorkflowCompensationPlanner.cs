// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Pure reverse-graph rollback round planner shared by every persistence provider.
/// </summary>
/// <remarks>
/// Computes the next rollback round from the frozen forward workflow graph and armed pending descriptors: for every
/// forward step that has at least one pending armed descriptor and whose transitive forward successors have NO
/// pending armed descriptors, selects that step's highest-ordinal pending armed descriptor. Forward edges include
/// both parent-to-child (<see cref="WorkflowMemberProjection.ParentId"/>) and branch-to-join
/// (<see cref="WorkflowMemberProjection.JoinId"/>) dependencies so a join always undoes before its branches and every
/// branch undoes before the fan-out parent.
/// </remarks>
[PublicAPI]
public static class JobWorkflowCompensationPlanner
{
    /// <summary>
    /// Computes the descriptors ready to run in the next rollback round, ordered stably by
    /// (<see cref="JobCompensationDescriptorEntity.StepId"/>, <see cref="JobCompensationDescriptorEntity.Ordinal"/>).
    /// </summary>
    /// <param name="forwardMembers">All forward (non-completion, non-undo) workflow step projections.</param>
    /// <param name="descriptors">All compensation descriptors belonging to the workflow.</param>
    /// <returns>
    /// <see cref="CompensationRoundPlan"/> indicating whether rollback is complete, ready with a non-empty batch, or
    /// blocked by an invariant incident (pending armed descriptors exist but none are unblocked, e.g., due to a cycle or
    /// orphan step reference).
    /// </returns>
    public static CompensationRoundPlan PlanNextRound(
        IReadOnlyList<WorkflowMemberProjection> forwardMembers,
        IReadOnlyList<JobCompensationDescriptorEntity> descriptors
    )
    {
        Argument.IsNotNull(forwardMembers);
        Argument.IsNotNull(descriptors);

        // Pick the highest-ordinal pending armed descriptor per step.
        Dictionary<Guid, JobCompensationDescriptorEntity>? pendingByStep = null;

        for (var i = 0; i < descriptors.Count; i++)
        {
            var descriptor = descriptors[i];
            if (!descriptor.IsArmed || descriptor.State != JobCompensationDescriptorState.Pending)
            {
                continue;
            }

            pendingByStep ??= [];
            if (!pendingByStep.TryGetValue(descriptor.StepId, out var current) || descriptor.Ordinal > current.Ordinal)
            {
                pendingByStep[descriptor.StepId] = descriptor;
            }
        }

        if (pendingByStep is null || pendingByStep.Count == 0)
        {
            return CompensationRoundPlan.Complete;
        }

        // Build adjacency list for forward graph edges:
        // 1. ParentId -> Id (Then, Catch, DecisionPath, WaitFor, FanOut->Branch, FanOut->Join)
        // 2. Branch (Id) -> JoinId (Fan-out branch must undo AFTER its join)
        var nodeIds = new HashSet<Guid>(forwardMembers.Count);
        var forwardEdges = new Dictionary<Guid, List<Guid>>(forwardMembers.Count);

        for (var i = 0; i < forwardMembers.Count; i++)
        {
            nodeIds.Add(forwardMembers[i].Id);
        }

        for (var i = 0; i < forwardMembers.Count; i++)
        {
            var member = forwardMembers[i];
            if (member.ParentId is { } parentId && nodeIds.Contains(parentId))
            {
                _AddEdge(forwardEdges, parentId, member.Id);
            }

            if (member.JoinId is { } joinId && nodeIds.Contains(joinId))
            {
                _AddEdge(forwardEdges, member.Id, joinId);
            }
        }

        // Verify every pending descriptor belongs to a known forward step in the graph.
        foreach (var stepId in pendingByStep.Keys)
        {
            if (!nodeIds.Contains(stepId))
            {
                return CompensationRoundPlan.InvariantViolation(
                    $"Pending armed compensation descriptor references unknown forward step '{stepId}'."
                );
            }
        }

        // Memoized DFS: does any STRICT transitive forward successor of `node` have a pending armed descriptor
        // (or reach a cycle)? If a cycle is encountered, mark as blocked so the invariant check catches it cleanly.
        // State: 0 = unvisited, 1 = visiting (cycle), 2 = visited.
        var visitState = new Dictionary<Guid, byte>(nodeIds.Count);
        var hasPendingInSubtree = new Dictionary<Guid, bool>(nodeIds.Count);
        var cycleDetected = false;

        bool ComputeSubtreeHasPending(Guid nodeId)
        {
            if (visitState.TryGetValue(nodeId, out var state))
            {
                if (state == 1)
                {
                    cycleDetected = true;
                    return true;
                }

                return hasPendingInSubtree[nodeId];
            }

            visitState[nodeId] = 1;
            var anySuccessorHasPending = false;

            if (forwardEdges.TryGetValue(nodeId, out var successors))
            {
                for (var i = 0; i < successors.Count; i++)
                {
                    var successor = successors[i];
                    if (ComputeSubtreeHasPending(successor))
                    {
                        anySuccessorHasPending = true;
                    }
                }
            }

            visitState[nodeId] = 2;
            var selfOrSuccessorHasPending = anySuccessorHasPending || pendingByStep.ContainsKey(nodeId);
            hasPendingInSubtree[nodeId] = selfOrSuccessorHasPending;
            return selfOrSuccessorHasPending;
        }

        foreach (var nodeId in nodeIds)
        {
            _ = ComputeSubtreeHasPending(nodeId);
        }

        if (cycleDetected)
        {
            return CompensationRoundPlan.InvariantViolation(
                "Invariant violation: workflow forward graph contains a cycle blocking rollback round computation."
            );
        }

        var ready = new List<JobCompensationDescriptorEntity>(pendingByStep.Count);

        foreach (var (stepId, descriptor) in pendingByStep)
        {
            var blockedBySuccessor = false;
            if (forwardEdges.TryGetValue(stepId, out var successors))
            {
                for (var i = 0; i < successors.Count; i++)
                {
                    if (hasPendingInSubtree.TryGetValue(successors[i], out var subtreePending) && subtreePending)
                    {
                        blockedBySuccessor = true;
                        break;
                    }
                }
            }

            if (!blockedBySuccessor)
            {
                ready.Add(descriptor);
            }
        }

        if (ready.Count == 0)
        {
            return CompensationRoundPlan.InvariantViolation(
                "Invariant violation: pending armed compensations exist but no runnable rollback round could be scheduled."
            );
        }

        ready.Sort(
            static (a, b) =>
            {
                var stepCompare = a.StepId.CompareTo(b.StepId);
                return stepCompare != 0 ? stepCompare : a.Ordinal.CompareTo(b.Ordinal);
            }
        );

        return CompensationRoundPlan.Schedule(ready);
    }

    private static void _AddEdge(Dictionary<Guid, List<Guid>> edges, Guid from, Guid to)
    {
        if (!edges.TryGetValue(from, out var list))
        {
            list = [];
            edges[from] = list;
        }

        if (!list.Contains(to))
        {
            list.Add(to);
        }
    }
}

/// <summary>Result of <see cref="JobWorkflowCompensationPlanner.PlanNextRound"/>.</summary>
[PublicAPI]
public sealed record CompensationRoundPlan
{
    /// <summary>No pending armed descriptors remain; rollback has finished.</summary>
    public static CompensationRoundPlan Complete { get; } = new() { IsComplete = true, ReadyDescriptors = [] };

    /// <summary>Creates a plan that schedules <paramref name="ready"/> in the next rollback round.</summary>
    public static CompensationRoundPlan Schedule(IReadOnlyList<JobCompensationDescriptorEntity> ready) =>
        new() { ReadyDescriptors = ready };

    /// <summary>Creates an invariant-violation result so the workflow halts in <see cref="JobWorkflowStatus.CompensationFailed"/>.</summary>
    public static CompensationRoundPlan InvariantViolation(string diagnostic) =>
        new()
        {
            HasInvariantViolation = true,
            InvariantDiagnostic = diagnostic,
            ReadyDescriptors = [],
        };

    /// <summary><see langword="true"/> when no pending armed descriptors remain.</summary>
    public bool IsComplete { get; init; }

    /// <summary><see langword="true"/> when pending armed descriptors exist but no valid round can be scheduled.</summary>
    public bool HasInvariantViolation { get; init; }

    /// <summary>Bounded diagnostic message when <see cref="HasInvariantViolation"/> is <see langword="true"/>.</summary>
    public string? InvariantDiagnostic { get; init; }

    /// <summary>Descriptors to materialize as undo jobs in this round, ordered by (StepId, Ordinal).</summary>
    public required IReadOnlyList<JobCompensationDescriptorEntity> ReadyDescriptors { get; init; }
}
