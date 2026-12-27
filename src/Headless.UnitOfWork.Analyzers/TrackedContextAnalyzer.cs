// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.UnitOfWork.Analyzers;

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

            bool changed;

            do
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                changed = false;

                foreach (var block in graph.Blocks)
                {
                    var exit = _Apply(graph, block, entries[block.Ordinal], captures, report: false);

                    changed |= _Flow(graph, block.FallThroughSuccessor, exit, entries, captures);
                    changed |= _Flow(graph, block.ConditionalSuccessor, exit, entries, captures);
                }
            } while (changed);

            return entries;
        }

        private bool _Flow(
            ControlFlowGraph graph,
            ControlFlowBranch? branch,
            ImmutableHashSet<ISymbol> state,
            ImmutableHashSet<ISymbol>[] entries,
            ImmutableDictionary<CaptureId, IOperation> captures
        )
        {
            if (branch?.Destination is not { } destination)
            {
                return false;
            }

            // The graph jumps past a finally block, so what it does, such as clearing the tracker, is applied here.
            foreach (var region in branch.FinallyRegions)
            {
                for (var ordinal = region.FirstBlockOrdinal; ordinal <= region.LastBlockOrdinal; ordinal++)
                {
                    state = _Apply(graph, graph.Blocks[ordinal], state, captures, report: false);
                }
            }

            var merged = entries[destination.Ordinal].Union(state);

            if (merged.Count == entries[destination.Ordinal].Count)
            {
                return false;
            }

            entries[destination.Ordinal] = merged;

            return true;
        }

        private ImmutableHashSet<ISymbol> _Apply(
            ControlFlowGraph graph,
            BasicBlock block,
            ImmutableHashSet<ISymbol> state,
            ImmutableDictionary<CaptureId, IOperation> captures,
            bool report
        )
        {
            foreach (var operation in block.Operations)
            {
                state = _Visit(graph, operation, state, captures, report);
            }

            return block.BranchValue is { } value ? _Visit(graph, value, state, captures, report) : state;
        }

        // Operands run before the operation that uses them, so the children come first.
        private ImmutableHashSet<ISymbol> _Visit(
            ControlFlowGraph graph,
            IOperation operation,
            ImmutableHashSet<ISymbol> state,
            ImmutableDictionary<CaptureId, IOperation> captures,
            bool report
        )
        {
            foreach (var child in operation.ChildOperations)
            {
                state = _Visit(graph, child, state, captures, report);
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
                    return _Run(graph, invocation, state, captures, report);
                case IInvocationOperation invocation:
                    if (tracking.ClearedContext(invocation, captures) is { } cleared)
                    {
                        return state.Remove(cleared);
                    }

                    return tracking.TrackedContext(invocation, captures) is { } tracked ? state.Add(tracked) : state;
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
                    _Block(argument.Value) is { Symbol.Parameters.Length: > 0 } function
                    && UnitScope.IsUnitOfWork(function.Symbol.Parameters[0].Type, unitOfWorkType)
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
