// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports <c>IUnitOfWorkFactory.RunAsync(db, …)</c> on a context that the same method may already have left tracking
/// entities. The call throws at run time, often only on the data that takes that path, such as an empty database.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TrackedContextAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.TrackedContext];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(_OnCompilationStart);
    }

    private static void _OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var compilation = context.Compilation;

        if (
            compilation.GetTypeByMetadataName("Headless.UnitOfWork.IUnitOfWorkFactory") is not { } factory
            || compilation.GetTypeByMetadataName("Headless.UnitOfWork.IUnitOfWork") is not { } unitOfWork
            || compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbContext") is not { } dbContext
            || compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbSet`1") is not { } dbSet
            || compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker")
                is not { } changeTracker
        )
        {
            return;
        }

        var tracking = new ContextTracking(factory, dbContext, dbSet, changeTracker);

        context.RegisterOperationBlockStartAction(blockContext =>
        {
            // A flow graph is built only for a member that calls RunAsync, because nearly none does.
            var runs = new ConcurrentBag<IInvocationOperation>();

            blockContext.RegisterOperationAction(
                operationContext =>
                {
                    var invocation = (IInvocationOperation)operationContext.Operation;

                    if (tracking.IsRun(invocation))
                    {
                        runs.Add(invocation);
                    }
                },
                OperationKind.Invocation
            );

            blockContext.RegisterOperationBlockEndAction(endContext =>
            {
                foreach (var block in endContext.OperationBlocks)
                {
                    if (runs.Any(run => block.Syntax.Span.Contains(run.Syntax.Span)))
                    {
                        new Walker(tracking, unitOfWork, block.SemanticModel, endContext).Report(
                            endContext.GetControlFlowGraph(block)
                        );
                    }
                }
            });
        });
    }

    /// <summary>Follows which contexts may track entities along every path through a method and the functions inside it.</summary>
    private sealed class Walker(
        ContextTracking tracking,
        INamedTypeSymbol unitOfWorkType,
        SemanticModel? model,
        OperationBlockAnalysisContext context
    )
    {
        private static readonly ImmutableHashSet<ISymbol> _None = ImmutableHashSet.Create<ISymbol>(
            SymbolEqualityComparer.Default
        );

        /// <summary>Reports every run in the graph that a tracking call can reach, and every one in its nested functions.</summary>
        public void Report(ControlFlowGraph graph)
        {
            var captures = _Captures(graph);
            var entries = _Solve(graph, captures);

            foreach (var block in graph.Blocks)
            {
                _Apply(graph, block, entries[block.Ordinal], captures, report: true);
            }

            foreach (var function in graph.LocalFunctions)
            {
                Report(graph.GetLocalFunctionControlFlowGraph(function, context.CancellationToken));
            }
        }

        /// <summary>The contexts that may track entities on entry to each block. The last block is the exit.</summary>
        private ImmutableHashSet<ISymbol>[] _Solve(
            ControlFlowGraph graph,
            ImmutableDictionary<CaptureId, IOperation> captures
        )
        {
            var entries = new ImmutableHashSet<ISymbol>[graph.Blocks.Length];

            for (var index = 0; index < entries.Length; index++)
            {
                entries[index] = _None;
            }

            var handlerEdges = _CollectHandlerEdges(graph.Root);
            bool changed;

            do
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                changed = false;

                foreach (var block in graph.Blocks)
                {
                    var observed = entries[block.Ordinal];
                    var exit = _Apply(graph, block, observed, captures, report: false, ref observed);

                    changed |= _PropagateToHandlers(block.Ordinal, observed, handlerEdges, entries);
                    changed |= _Flow(graph, block.FallThroughSuccessor, exit, entries, captures, handlerEdges);
                    changed |= _Flow(graph, block.ConditionalSuccessor, exit, entries, captures, handlerEdges);
                }
            } while (changed);

            return entries;
        }

        private bool _Flow(
            ControlFlowGraph graph,
            ControlFlowBranch? branch,
            ImmutableHashSet<ISymbol> state,
            ImmutableHashSet<ISymbol>[] entries,
            ImmutableDictionary<CaptureId, IOperation> captures,
            List<HandlerEdge> handlerEdges
        )
        {
            if (branch?.Destination is not { } destination)
            {
                return false;
            }

            var changed = false;
            ImmutableHashSet<ISymbol>? current = state;

            // The graph jumps past a finally block, so what it does, such as clearing the tracker, is evaluated over its
            // own control flow here, and its entry state is also merged into the graph so diagnostics inside it see it.
            foreach (var region in branch.FinallyRegions)
            {
                changed |= _Merge(entries, region.FirstBlockOrdinal, current);
                current = _ApplyFinally(graph, region, current, captures, handlerEdges);

                if (current is null)
                {
                    return changed;
                }
            }

            changed |= _Merge(entries, destination.Ordinal, current);

            return changed;
        }

        private ImmutableHashSet<ISymbol>? _ApplyFinally(
            ControlFlowGraph graph,
            ControlFlowRegion region,
            ImmutableHashSet<ISymbol> entryState,
            ImmutableDictionary<CaptureId, IOperation> captures,
            List<HandlerEdge> handlerEdges
        )
        {
            var first = region.FirstBlockOrdinal;
            var last = region.LastBlockOrdinal;
            var count = last - first + 1;

            if (count <= 0)
            {
                return entryState;
            }

            var localEntries = new ImmutableHashSet<ISymbol>?[count];
            localEntries[0] = entryState;
            ImmutableHashSet<ISymbol>? exitState = null;
            bool changed;

            do
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                changed = false;

                for (var offset = 0; offset < count; offset++)
                {
                    if (localEntries[offset] is not { } state)
                    {
                        continue;
                    }

                    var ordinal = first + offset;
                    var block = graph.Blocks[ordinal];
                    var observed = state;
                    var exit = _Apply(graph, block, state, captures, report: false, ref observed);

                    foreach (var edge in handlerEdges)
                    {
                        if (
                            ordinal >= edge.FirstOrdinal
                            && ordinal <= edge.LastOrdinal
                            && edge.TargetOrdinal >= first
                            && edge.TargetOrdinal <= last
                        )
                        {
                            changed |= _MergeNullable(localEntries, edge.TargetOrdinal - first, observed);
                        }
                    }

                    changed |= _FlowInFinally(
                        graph,
                        region,
                        block,
                        block.FallThroughSuccessor,
                        exit,
                        localEntries,
                        captures,
                        handlerEdges,
                        ref exitState
                    );
                    changed |= _FlowInFinally(
                        graph,
                        region,
                        block,
                        block.ConditionalSuccessor,
                        exit,
                        localEntries,
                        captures,
                        handlerEdges,
                        ref exitState
                    );
                }
            } while (changed);

            return exitState;
        }

        private bool _FlowInFinally(
            ControlFlowGraph graph,
            ControlFlowRegion finallyRegion,
            BasicBlock source,
            ControlFlowBranch? branch,
            ImmutableHashSet<ISymbol> state,
            ImmutableHashSet<ISymbol>?[] localEntries,
            ImmutableDictionary<CaptureId, IOperation> captures,
            List<HandlerEdge> handlerEdges,
            ref ImmutableHashSet<ISymbol>? exitState
        )
        {
            if (branch is null)
            {
                return false;
            }

            if (branch.Destination is { } destination)
            {
                var first = finallyRegion.FirstBlockOrdinal;
                var last = finallyRegion.LastBlockOrdinal;

                if (destination.Ordinal < first || destination.Ordinal > last)
                {
                    return false;
                }

                ImmutableHashSet<ISymbol>? current = state;
                foreach (var nestedFinally in branch.FinallyRegions)
                {
                    current = _ApplyFinally(graph, nestedFinally, current, captures, handlerEdges);
                    if (current is null)
                    {
                        return false;
                    }
                }

                return _MergeNullable(localEntries, destination.Ordinal - first, current);
            }

            if (
                branch.Semantics is ControlFlowBranchSemantics.StructuredExceptionHandling
                && _IsDirectExitOf(source, finallyRegion)
            )
            {
                exitState = exitState is null ? state : exitState.Union(state);
            }

            return false;
        }

        private static bool _IsDirectExitOf(BasicBlock block, ControlFlowRegion finallyRegion)
        {
            for (var current = block.EnclosingRegion; current is not null; current = current.EnclosingRegion)
            {
                if (ReferenceEquals(current, finallyRegion))
                {
                    return true;
                }

                if (current.Kind is ControlFlowRegionKind.Finally or ControlFlowRegionKind.Filter)
                {
                    return false;
                }
            }

            return false;
        }

        private static List<HandlerEdge> _CollectHandlerEdges(ControlFlowRegion root)
        {
            var edges = new List<HandlerEdge>();
            collect(root, edges);
            return edges;

            static void collect(ControlFlowRegion region, List<HandlerEdge> edges)
            {
                if (region.Kind is ControlFlowRegionKind.TryAndCatch)
                {
                    var tryRegion = region.NestedRegions.FirstOrDefault(r => r.Kind is ControlFlowRegionKind.Try);
                    if (tryRegion is not null)
                    {
                        foreach (var nested in region.NestedRegions)
                        {
                            if (nested.Kind is ControlFlowRegionKind.Catch)
                            {
                                edges.Add(
                                    new(
                                        tryRegion.FirstBlockOrdinal,
                                        tryRegion.LastBlockOrdinal,
                                        nested.FirstBlockOrdinal
                                    )
                                );
                            }
                            else if (nested.Kind is ControlFlowRegionKind.FilterAndHandler)
                            {
                                var filter = nested.NestedRegions.FirstOrDefault(r =>
                                    r.Kind is ControlFlowRegionKind.Filter
                                );
                                var handler = nested.NestedRegions.FirstOrDefault(r =>
                                    r.Kind is ControlFlowRegionKind.Catch
                                );

                                if (filter is not null)
                                {
                                    edges.Add(
                                        new(
                                            tryRegion.FirstBlockOrdinal,
                                            tryRegion.LastBlockOrdinal,
                                            filter.FirstBlockOrdinal
                                        )
                                    );

                                    if (handler is not null)
                                    {
                                        edges.Add(
                                            new(
                                                filter.FirstBlockOrdinal,
                                                filter.LastBlockOrdinal,
                                                handler.FirstBlockOrdinal
                                            )
                                        );
                                    }
                                }
                                else if (handler is not null)
                                {
                                    edges.Add(
                                        new(
                                            tryRegion.FirstBlockOrdinal,
                                            tryRegion.LastBlockOrdinal,
                                            handler.FirstBlockOrdinal
                                        )
                                    );
                                }
                            }
                        }
                    }
                }
                else if (region.Kind is ControlFlowRegionKind.TryAndFinally)
                {
                    var tryRegion = region.NestedRegions.FirstOrDefault(r => r.Kind is ControlFlowRegionKind.Try);
                    var finallyRegion = region.NestedRegions.FirstOrDefault(r =>
                        r.Kind is ControlFlowRegionKind.Finally
                    );

                    if (tryRegion is not null && finallyRegion is not null)
                    {
                        edges.Add(
                            new(
                                tryRegion.FirstBlockOrdinal,
                                tryRegion.LastBlockOrdinal,
                                finallyRegion.FirstBlockOrdinal
                            )
                        );
                    }
                }

                foreach (var nested in region.NestedRegions)
                {
                    collect(nested, edges);
                }
            }
        }

        private static bool _PropagateToHandlers(
            int ordinal,
            ImmutableHashSet<ISymbol> observed,
            List<HandlerEdge> handlerEdges,
            ImmutableHashSet<ISymbol>[] entries
        )
        {
            var changed = false;

            foreach (var edge in handlerEdges)
            {
                if (ordinal >= edge.FirstOrdinal && ordinal <= edge.LastOrdinal)
                {
                    changed |= _Merge(entries, edge.TargetOrdinal, observed);
                }
            }

            return changed;
        }

        private static bool _Merge(ImmutableHashSet<ISymbol>[] entries, int ordinal, ImmutableHashSet<ISymbol> state)
        {
            var merged = entries[ordinal].Union(state);
            if (merged.Count == entries[ordinal].Count)
            {
                return false;
            }

            entries[ordinal] = merged;
            return true;
        }

        private static bool _MergeNullable(
            ImmutableHashSet<ISymbol>?[] entries,
            int index,
            ImmutableHashSet<ISymbol> state
        )
        {
            if (entries[index] is not { } existing)
            {
                entries[index] = state;
                return true;
            }

            var merged = existing.Union(state);
            if (merged.Count == existing.Count)
            {
                return false;
            }

            entries[index] = merged;
            return true;
        }

        [StructLayout(LayoutKind.Auto)]
        private readonly record struct HandlerEdge(int FirstOrdinal, int LastOrdinal, int TargetOrdinal);

        private ImmutableHashSet<ISymbol> _Apply(
            ControlFlowGraph graph,
            BasicBlock block,
            ImmutableHashSet<ISymbol> state,
            ImmutableDictionary<CaptureId, IOperation> captures,
            bool report
        )
        {
            var observed = state;
            return _Apply(graph, block, state, captures, report, ref observed);
        }

        private ImmutableHashSet<ISymbol> _Apply(
            ControlFlowGraph graph,
            BasicBlock block,
            ImmutableHashSet<ISymbol> state,
            ImmutableDictionary<CaptureId, IOperation> captures,
            bool report,
            ref ImmutableHashSet<ISymbol> observed
        )
        {
            foreach (var operation in block.Operations)
            {
                state = _Visit(graph, operation, state, captures, report, ref observed);
            }

            return block.BranchValue is { } value ? _Visit(graph, value, state, captures, report, ref observed) : state;
        }

        // Operands run before the operation that uses them, so the children come first.
        private ImmutableHashSet<ISymbol> _Visit(
            ControlFlowGraph graph,
            IOperation operation,
            ImmutableHashSet<ISymbol> state,
            ImmutableDictionary<CaptureId, IOperation> captures,
            bool report,
            ref ImmutableHashSet<ISymbol> observed
        )
        {
            foreach (var child in operation.ChildOperations)
            {
                state = _Visit(graph, child, state, captures, report, ref observed);
            }

            switch (operation)
            {
                case IFlowAnonymousFunctionOperation function when report:
                    Report(graph.GetAnonymousFunctionControlFlowGraph(function, context.CancellationToken));

                    return state;
                // A new context in the variable, as in a loop that creates one per round, tracks nothing yet.
                case ISimpleAssignmentOperation assignment
                    when tracking.ContextTarget(assignment.Target) is { } reassigned:
                    return state.Remove(reassigned);
                case IInvocationOperation invocation when tracking.IsRun(invocation):
                    state = _Run(graph, invocation, state, captures, report);
                    observed = observed.Union(state);
                    return state;
                case IInvocationOperation invocation:
                    if (tracking.ClearedContext(invocation, captures) is { } cleared)
                    {
                        return state.Remove(cleared);
                    }

                    if (tracking.TrackedContext(invocation, captures) is { } tracked)
                    {
                        observed = observed.Add(tracked);
                        return state.Add(tracked);
                    }

                    return state;
                default:
                    return state;
            }
        }

        private ImmutableHashSet<ISymbol> _Run(
            ControlFlowGraph graph,
            IInvocationOperation run,
            ImmutableHashSet<ISymbol> state,
            ImmutableDictionary<CaptureId, IOperation> captures,
            bool report
        )
        {
            if (
                report
                && tracking.RunContext(run, captures) is { } dbContext
                && state.Contains(dbContext)
                && !_MayJoin(run)
            )
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(DiagnosticDescriptors.TrackedContext, run.Syntax.GetLocation(), dbContext.Name)
                );
            }

            // What the block leaves tracked is still tracked after the unit commits.
            foreach (var argument in run.Arguments)
            {
                // The callback that resolves a conflict takes no unit, and runs only once the block has rolled back.
                if (
                    _Block(argument.Value) is { Symbol.Parameters: { Length: > 0 } parameters } function
                    && (
                        UnitScope.IsUnitOfWork(parameters[0].Type, unitOfWorkType)
                        || run.TargetMethod.Name is "RunAsync"
                    )
                )
                {
                    var body = graph.GetAnonymousFunctionControlFlowGraph(function, context.CancellationToken);
                    var entries = _Solve(body, _Captures(body));

                    state = state.Union(entries[entries.Length - 1]);
                }
            }

            return state;
        }

        // A unit in scope may be live on this context. The block then joins it, which allows tracked entities.
        private bool _MayJoin(IInvocationOperation run) =>
            model is not null
            && run.Syntax is InvocationExpressionSyntax syntax
            && UnitScope.Find(model, syntax, unitOfWorkType, context.CancellationToken) is not null;

        private static IFlowAnonymousFunctionOperation? _Block(IOperation argument) =>
            argument switch
            {
                IFlowAnonymousFunctionOperation function => function,
                IDelegateCreationOperation creation => _Block(creation.Target),
                IConversionOperation conversion => _Block(conversion.Operand),
                _ => null,
            };

        private static ImmutableDictionary<CaptureId, IOperation> _Captures(ControlFlowGraph graph)
        {
            var captures = ImmutableDictionary.CreateBuilder<CaptureId, IOperation>();

            foreach (var capture in graph.Blocks.SelectMany(block => block.Operations).OfType<IFlowCaptureOperation>())
            {
                // The two arms of a conditional share an id, so the first one stands for both.
                if (!captures.ContainsKey(capture.Id))
                {
                    captures.Add(capture.Id, capture.Value);
                }
            }

            return captures.ToImmutable();
        }
    }
}
