// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Testing.Database.Internal;

/// <summary>
/// Computes a deterministic foreign-key deletion order (children before parents) and isolates every foreign-key cycle
/// as a strongly connected component using Tarjan's algorithm in O(V + E) time.
/// </summary>
internal static class TableGraph
{
    public static TableGraphResult Build(
        IReadOnlyList<DatabaseTable> tables,
        IReadOnlyList<(DatabaseTable Child, DatabaseTable Parent)> foreignKeys,
        StringComparer comparer
    )
    {
        var typed = new TableForeignKey[foreignKeys.Count];

        for (var i = 0; i < foreignKeys.Count; i++)
        {
            typed[i] = new TableForeignKey(foreignKeys[i].Child, foreignKeys[i].Parent);
        }

        return Build(tables, typed, comparer);
    }

    public static TableGraphResult Build(
        IReadOnlyList<DatabaseTable> tables,
        IReadOnlyList<TableForeignKey> foreignKeys,
        StringComparer comparer
    )
    {
        if (tables.Count == 0)
        {
            return new TableGraphResult([], [], []);
        }

        var tableComparer = new DatabaseTableComparer(comparer);
        var sortedTables = tables
            .OrderBy(static t => t.Schema, comparer)
            .ThenBy(static t => t.Name, comparer)
            .ToArray();

        var indexByTable = new Dictionary<DatabaseTable, int>(sortedTables.Length, tableComparer);

        for (var i = 0; i < sortedTables.Length; i++)
        {
            indexByTable[sortedTables[i]] = i;
        }

        // Directed edge: parent -> child ("deleting parent depends on deleting child first").
        // Tarjan's SCC emits sinks (children with no dependents) first, giving exact child-before-parent order,
        // and groups any mutually reachable cycle tables into one SCC positioned between its children and parents.
        var adjacency = new List<int>[sortedTables.Length];

        for (var i = 0; i < adjacency.Length; i++)
        {
            adjacency[i] = [];
        }

        Dictionary<DatabaseTable, List<DatabaseTable>>? cascadeChildrenByParent = null;
        Dictionary<DatabaseTable, List<int>>? resettableChildrenByNonResettableParent = null;

        foreach (var fk in foreignKeys)
        {
            var hasChild = indexByTable.TryGetValue(fk.Child, out var childIdx);
            var hasParent = indexByTable.TryGetValue(fk.Parent, out var parentIdx);

            if (hasChild && hasParent)
            {
                // Self-references are deleted safely by a single DELETE statement and do not form a multi-table cycle.
                if (childIdx != parentIdx && !adjacency[parentIdx].Contains(childIdx))
                {
                    adjacency[parentIdx].Add(childIdx);
                }

                continue;
            }

            // Track cascading deletes into non-resettable (preserved/filtered-out) tables so any resettable table
            // referencing them is deleted before the upstream resettable parent (or joins its cycle).
            if (!hasChild && fk.IsCascadeDelete)
            {
                cascadeChildrenByParent ??= [with(tableComparer)];

                if (!cascadeChildrenByParent.TryGetValue(fk.Parent, out var children))
                {
                    cascadeChildrenByParent[fk.Parent] = children = [];
                }

                children.Add(fk.Child);
            }
            else if (hasChild && !hasParent)
            {
                resettableChildrenByNonResettableParent ??= [with(tableComparer)];

                if (!resettableChildrenByNonResettableParent.TryGetValue(fk.Parent, out var childIndices))
                {
                    resettableChildrenByNonResettableParent[fk.Parent] = childIndices = [];
                }

                if (!childIndices.Contains(childIdx))
                {
                    childIndices.Add(childIdx);
                }
            }
        }

        if (cascadeChildrenByParent is not null && resettableChildrenByNonResettableParent is not null)
        {
            var visited = new HashSet<DatabaseTable>(tableComparer);
            var queue = new Queue<DatabaseTable>();

            for (var parentIdx = 0; parentIdx < sortedTables.Length; parentIdx++)
            {
                if (!cascadeChildrenByParent.TryGetValue(sortedTables[parentIdx], out var firstHop))
                {
                    continue;
                }

                visited.Clear();
                queue.Clear();

                foreach (var nonResettable in firstHop)
                {
                    if (visited.Add(nonResettable))
                    {
                        queue.Enqueue(nonResettable);
                    }
                }

                while (queue.Count > 0)
                {
                    var current = queue.Dequeue();

                    if (resettableChildrenByNonResettableParent.TryGetValue(current, out var dependentChildren))
                    {
                        foreach (var childIdx in dependentChildren)
                        {
                            if (childIdx != parentIdx && !adjacency[parentIdx].Contains(childIdx))
                            {
                                adjacency[parentIdx].Add(childIdx);
                            }
                        }
                    }

                    if (cascadeChildrenByParent.TryGetValue(current, out var nextHop))
                    {
                        foreach (var next in nextHop)
                        {
                            if (visited.Add(next))
                            {
                                queue.Enqueue(next);
                            }
                        }
                    }
                }
            }
        }

        for (var i = 0; i < adjacency.Length; i++)
        {
            adjacency[i].Sort();
        }

        var indices = new int[sortedTables.Length];
        Array.Fill(indices, -1);
        var lowlinks = new int[sortedTables.Length];
        var onStack = new bool[sortedTables.Length];
        var stack = new Stack<int>();
        var currentIndex = 0;

        var groups = new List<TableDeleteGroup>();
        var orderedTables = new List<DatabaseTable>(sortedTables.Length);
        var cyclicalTables = new List<DatabaseTable>();

        for (var v = 0; v < sortedTables.Length; v++)
        {
            if (indices[v] == -1)
            {
                _StrongConnect(
                    v,
                    sortedTables,
                    adjacency,
                    indices,
                    lowlinks,
                    onStack,
                    stack,
                    ref currentIndex,
                    groups,
                    orderedTables,
                    cyclicalTables
                );
            }
        }

        return new TableGraphResult(orderedTables, groups, cyclicalTables);
    }

    private static void _StrongConnect(
        int startVertex,
        DatabaseTable[] sortedTables,
        List<int>[] adjacency,
        int[] indices,
        int[] lowlinks,
        bool[] onStack,
        Stack<int> stack,
        ref int currentIndex,
        List<TableDeleteGroup> groups,
        List<DatabaseTable> orderedTables,
        List<DatabaseTable> cyclicalTables
    )
    {
        // Iterative Tarjan avoids stack overflow on deep FK chains.
        var callStack = new Stack<(int Vertex, int EdgeIndex)>();
        indices[startVertex] = currentIndex;
        lowlinks[startVertex] = currentIndex;
        currentIndex++;
        stack.Push(startVertex);
        onStack[startVertex] = true;
        callStack.Push((startVertex, 0));

        while (callStack.Count > 0)
        {
            var (v, edgeIdx) = callStack.Pop();
            var neighbors = adjacency[v];

            if (edgeIdx < neighbors.Count)
            {
                callStack.Push((v, edgeIdx + 1));
                var w = neighbors[edgeIdx];

                if (indices[w] == -1)
                {
                    indices[w] = currentIndex;
                    lowlinks[w] = currentIndex;
                    currentIndex++;
                    stack.Push(w);
                    onStack[w] = true;
                    callStack.Push((w, 0));
                }
                else if (onStack[w])
                {
                    lowlinks[v] = Math.Min(lowlinks[v], indices[w]);
                }
            }
            else
            {
                if (callStack.Count > 0)
                {
                    var parent = callStack.Peek().Vertex;
                    lowlinks[parent] = Math.Min(lowlinks[parent], lowlinks[v]);
                }

                if (lowlinks[v] == indices[v])
                {
                    var component = new List<int>();

                    while (true)
                    {
                        var w = stack.Pop();
                        onStack[w] = false;
                        component.Add(w);

                        if (w == v)
                        {
                            break;
                        }
                    }

                    component.Sort();
                    var componentTables = new DatabaseTable[component.Count];

                    for (var i = 0; i < component.Count; i++)
                    {
                        componentTables[i] = sortedTables[component[i]];
                    }

                    var isCycle = componentTables.Length > 1;
                    groups.Add(new TableDeleteGroup(componentTables, isCycle));
                    orderedTables.AddRange(componentTables);

                    if (isCycle)
                    {
                        cyclicalTables.AddRange(componentTables);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Returns every non-resettable table reachable from <paramref name="roots"/> via <c>ON DELETE CASCADE</c> foreign
    /// keys, so cycle constraint handling can include foreign keys bridging through preserved or filtered-out tables.
    /// </summary>
    public static HashSet<DatabaseTable> FindCascadeAffectedNonResettableTables(
        IReadOnlyCollection<DatabaseTable> roots,
        IReadOnlyList<TableForeignKey> foreignKeys,
        IReadOnlySet<DatabaseTable> resettableTables,
        StringComparer comparer
    )
    {
        var tableComparer = new DatabaseTableComparer(comparer);
        var affected = new HashSet<DatabaseTable>(tableComparer);

        if (roots.Count == 0 || foreignKeys.Count == 0)
        {
            return affected;
        }

        Dictionary<DatabaseTable, List<DatabaseTable>>? cascadeChildrenByParent = null;

        foreach (var fk in foreignKeys)
        {
            if (!fk.IsCascadeDelete || resettableTables.Contains(fk.Child))
            {
                continue;
            }

            cascadeChildrenByParent ??= [with(tableComparer)];

            if (!cascadeChildrenByParent.TryGetValue(fk.Parent, out var children))
            {
                cascadeChildrenByParent[fk.Parent] = children = [];
            }

            children.Add(fk.Child);
        }

        if (cascadeChildrenByParent is null)
        {
            return affected;
        }

        var queue = new Queue<DatabaseTable>();

        foreach (var root in roots)
        {
            if (!cascadeChildrenByParent.TryGetValue(root, out var firstHop))
            {
                continue;
            }

            foreach (var child in firstHop)
            {
                if (affected.Add(child))
                {
                    queue.Enqueue(child);
                }
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();

            if (!cascadeChildrenByParent.TryGetValue(current, out var nextHop))
            {
                continue;
            }

            foreach (var next in nextHop)
            {
                if (affected.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return affected;
    }

    internal sealed class DatabaseTableComparer(StringComparer comparer) : IEqualityComparer<DatabaseTable>
    {
        public bool Equals(DatabaseTable x, DatabaseTable y)
        {
            var schemaEqual =
                (x.Schema is null && y.Schema is null)
                || (x.Schema is not null && y.Schema is not null && comparer.Equals(x.Schema, y.Schema));

            return schemaEqual && comparer.Equals(x.Name, y.Name);
        }

        public int GetHashCode(DatabaseTable obj)
        {
            var schemaHash = obj.Schema is null ? 0 : comparer.GetHashCode(obj.Schema);
            return HashCode.Combine(schemaHash, comparer.GetHashCode(obj.Name));
        }
    }
}

internal readonly record struct TableForeignKey(
    DatabaseTable Child,
    DatabaseTable Parent,
    bool IsCascadeDelete = false
);

internal sealed record TableDeleteGroup(IReadOnlyList<DatabaseTable> Tables, bool IsCycle);

internal sealed record TableGraphResult(
    IReadOnlyList<DatabaseTable> OrderedTables,
    IReadOnlyList<TableDeleteGroup> OrderedGroups,
    IReadOnlyList<DatabaseTable> CyclicalTables
);
