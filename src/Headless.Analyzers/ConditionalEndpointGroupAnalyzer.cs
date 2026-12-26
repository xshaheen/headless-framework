// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a <c>MapEndpoints&lt;TGroup&gt;()</c> call that only some paths run, when a path without it still maps the group:
/// <c>MapEndpoints()</c> maps every group no earlier call mapped, so the condition does not leave the group out.
/// </summary>
/// <remarks>
/// The rule reads one method, lambda, or local function at a time and reports only what it can see there. One project can
/// hold several hosts, as a test project does, so a <c>MapEndpoints()</c> in another method proves nothing about this call.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ConditionalEndpointGroupAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.ConditionalEndpointGroup];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static startContext =>
        {
            var compilation = startContext.Compilation;
            var groupInterface = compilation.GetTypeByMetadataName("Headless.Api.IEndpointGroup");

            if (
                groupInterface?.GetMembers("Map").OfType<IMethodSymbol>().FirstOrDefault() is { } map
                && compilation.GetTypeByMetadataName("Headless.Hosting.IModule") is { } moduleInterface
                && compilation.GetTypeByMetadataName("Headless.Hosting.ModuleManifestAttribute") is { } manifest
            )
            {
                var types = new WiringTypes(map, moduleInterface, manifest);
                startContext.RegisterOperationAction(
                    operationContext => _Analyze(operationContext, types),
                    OperationKind.Invocation
                );
            }
        });
    }

    private static void _Analyze(OperationAnalysisContext context, WiringTypes types)
    {
        var call = (IInvocationOperation)context.Operation;

        // MapEndpoints() maps only what a module records, so a condition does leave out a group whose project has none.
        if (
            types.MappedBy(call) is not INamedTypeSymbol group
            || types.ModuleOf(group) is not { } module
            || context.GetControlFlowGraph() is not { } root
        )
        {
            return;
        }

        var graph = _GraphsIn(root, context.CancellationToken)
            .FirstOrDefault(graph => _InvocationsIn(graph).Any(invocation => invocation.Syntax == call.Syntax));

        if (graph is null)
        {
            return;
        }

        // Whatever a group's own Map leaves unmapped, MapEndpoints() maps later: the host does not start otherwise.
        var endMapsTheRest = ReferenceEquals(graph, root) && types.IsMapOfGroup(context.ContainingSymbol);

        if (new Walk(graph, call, group, module, types).IsMappedWithoutTheCall(endMapsTheRest))
        {
            context.ReportDiagnostic(
                Diagnostic.Create(
                    DiagnosticDescriptors.ConditionalEndpointGroup,
                    call.Syntax.GetLocation(),
                    group.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
                )
            );
        }
    }

    private static IEnumerable<ControlFlowGraph> _GraphsIn(ControlFlowGraph graph, CancellationToken cancellationToken)
    {
        yield return graph;

        var nested = graph
            .LocalFunctions.Select(function => graph.GetLocalFunctionControlFlowGraph(function, cancellationToken))
            .Concat(
                graph
                    .Blocks.SelectMany(_OperationsIn)
                    .OfType<IFlowAnonymousFunctionOperation>()
                    .Select(lambda => graph.GetAnonymousFunctionControlFlowGraph(lambda, cancellationToken))
            );

        foreach (var inner in nested.SelectMany(child => _GraphsIn(child, cancellationToken)))
        {
            yield return inner;
        }
    }

    private static IEnumerable<IInvocationOperation> _InvocationsIn(ControlFlowGraph graph) =>
        graph.Blocks.SelectMany(_OperationsIn).OfType<IInvocationOperation>();

    private static IEnumerable<IOperation> _OperationsIn(BasicBlock block)
    {
        var roots = block.BranchValue is { } value ? block.Operations.Add(value) : block.Operations;

        return roots.SelectMany(_InEvaluationOrder);
    }

    // The receiver and the arguments of a chained call run before the call itself.
    private static IEnumerable<IOperation> _InEvaluationOrder(IOperation operation)
    {
        foreach (var inner in operation.ChildOperations.SelectMany(_InEvaluationOrder))
        {
            yield return inner;
        }

        yield return operation;
    }

    /// <summary>What the paths that reach one point have in common.</summary>
    /// <param name="mapped">Every path mapped the group.</param>
    /// <param name="called">Some path ran the call under analysis.</param>
    /// <param name="added">Every path added the module that records the group.</param>
    private readonly struct Paths(bool mapped, bool called, bool added)
    {
        public bool Mapped { get; } = mapped;

        public bool Called { get; } = called;

        public bool Added { get; } = added;

        public Paths Or(Paths other) => new(Mapped && other.Mapped, Called || other.Called, Added && other.Added);

        public Paths Then(Paths next) => new(Mapped || next.Mapped, Called || next.Called, Added || next.Added);
    }

    /// <summary>Follows every path through one method body, lambda, or local function.</summary>
    private sealed class Walk(
        ControlFlowGraph graph,
        IInvocationOperation call,
        INamedTypeSymbol group,
        INamedTypeSymbol module,
        WiringTypes types
    )
    {
        // Null for a block no path from the start reaches. That includes catch and finally blocks, which the graph does not
        // connect to the code they guard, so a mapping inside one is not followed.
        private readonly Paths?[] _after = new Paths?[graph.Blocks.Length];

        // Each loop as the block it starts at and the later blocks that jump back there, in source order.
        private readonly (int Start, int[] Ends)[] _loops =
        [
            .. graph
                .Blocks.Select(start =>
                    (
                        Start: start.Ordinal,
                        Ends: start
                            .Predecessors.Select(branch => branch.Source.Ordinal)
                            .Where(end => end >= start.Ordinal)
                            .OrderBy(end => end)
                            .ToArray()
                    )
                )
                .Where(loop => loop.Ends.Length > 0),
        ];

        private readonly bool _addsModuleHere = _InvocationsIn(graph).Any(item => types.Adds(item, module));

        private bool _calledBeforeTheRest;
        private bool _restMapsTheGroup;

        public bool IsMappedWithoutTheCall(bool endMapsTheRest)
        {
            // Blocks are in source order, so only the jump back to the start of a loop points to an earlier one.
            foreach (var block in graph.Blocks)
            {
                if (_Before(block) is not { } paths)
                {
                    continue;
                }

                foreach (var invocation in _OperationsIn(block).OfType<IInvocationOperation>())
                {
                    paths = _Run(invocation, paths);
                }

                if (endMapsTheRest && block.Kind is BasicBlockKind.Exit)
                {
                    _MapTheRest(paths);
                }

                _after[block.Ordinal] = paths;
            }

            return _calledBeforeTheRest && _restMapsTheGroup;
        }

        private Paths _Run(IInvocationOperation invocation, Paths paths)
        {
            if (types.Adds(invocation, module))
            {
                return new Paths(paths.Mapped, paths.Called, added: true);
            }

            if (invocation.Syntax == call.Syntax)
            {
                return new Paths(mapped: true, called: true, paths.Added);
            }

            // Naming the module on another path maps the group there on purpose. After the call, it only fills the gaps.
            if (types.MapsEveryGroup(invocation) || (paths.Called && _MapsTheModule(invocation)))
            {
                _MapTheRest(paths);

                return new Paths(mapped: true, paths.Called, paths.Added);
            }

            return
                _MapsTheModule(invocation)
                || (types.MappedBy(invocation) is { } other && types.HaveSameEndpoints(other, group))
                ? new Paths(mapped: true, paths.Called, paths.Added)
                : paths;
        }

        private bool _MapsTheModule(IInvocationOperation invocation) =>
            SymbolEqualityComparer.Default.Equals(types.MappedBy(invocation), module);

        private void _MapTheRest(Paths paths)
        {
            _calledBeforeTheRest |= paths.Called;

            // A module added under a condition of its own is not there to be mapped on the other paths.
            _restMapsTheGroup |= !paths.Mapped && (paths.Added || !_addsModuleHere);
        }

        private Paths? _Before(BasicBlock block)
        {
            if (block.Kind is BasicBlockKind.Entry)
            {
                return new Paths(mapped: false, called: false, added: false);
            }

            Paths? before = null;

            foreach (var branch in block.Predecessors)
            {
                if (
                    branch.Source.Ordinal < block.Ordinal
                    && !_IsTakenOnlyForNull(branch)
                    && _after[branch.Source.Ordinal] is { } paths
                )
                {
                    var arriving = _LoopsLeft(branch.Source, block).Aggregate(paths, (all, loop) => all.Then(loop));
                    before = before?.Or(arriving) ?? arriving;
                }
            }

            return before;
        }

        /// <summary>
        /// What one run of each loop does that a path leaves here. A loop over groups or routes is no condition, so leaving
        /// it counts as having run its body.
        /// </summary>
        private IEnumerable<Paths> _LoopsLeft(BasicBlock source, BasicBlock target)
        {
            foreach (var (start, ends) in _loops)
            {
                var last = ends[ends.Length - 1];

                if (start <= source.Ordinal && source.Ordinal <= last && last < target.Ordinal)
                {
                    var bodies = ends.Select(end => _after[end]).OfType<Paths>().ToList();

                    if (bodies.Count > 0)
                    {
                        yield return bodies.Aggregate((all, body) => all.Or(body));
                    }
                }
            }
        }

        // `app?.MapEndpoints<TGroup>()` is about a missing application, not about leaving the group out.
        private static bool _IsTakenOnlyForNull(ControlFlowBranch branch) =>
            branch.Source.BranchValue is IIsNullOperation
            && branch.IsConditionalSuccessor == (branch.Source.ConditionKind is ControlFlowConditionKind.WhenTrue);
    }

    /// <summary>Recognizes the calls and types that wire endpoint groups.</summary>
    private sealed class WiringTypes(IMethodSymbol map, INamedTypeSymbol moduleInterface, INamedTypeSymbol manifest)
    {
        /// <summary>The group that <c>MapEndpoints&lt;TGroup&gt;()</c> names, or null for another call.</summary>
        public ITypeSymbol? MappedBy(IInvocationOperation invocation) =>
            _IsMapEndpoints(invocation.TargetMethod) && !invocation.TargetMethod.TypeArguments.IsEmpty
                ? invocation.TargetMethod.TypeArguments[0]
                : null;

        public bool MapsEveryGroup(IInvocationOperation invocation) =>
            _IsMapEndpoints(invocation.TargetMethod) && invocation.TargetMethod.TypeArguments.IsEmpty;

        public bool Adds(IInvocationOperation invocation, INamedTypeSymbol module) =>
            invocation.TargetMethod is { Name: "AddModule", TypeArguments.Length: 1 } method
            && _AreEqual(method.ContainingAssembly, moduleInterface.ContainingAssembly)
            && _AreEqual(method.TypeArguments[0], module);

        /// <summary>The module that records <paramref name="group"/>, which is the group itself when it is a module.</summary>
        public INamedTypeSymbol? ModuleOf(INamedTypeSymbol group)
        {
            if (group.AllInterfaces.Contains(moduleInterface, SymbolEqualityComparer.Default))
            {
                return group;
            }

            return group
                    .ContainingAssembly.GetAttributes()
                    .Where(attribute => _AreEqual(attribute.AttributeClass, manifest))
                    .SelectMany(attribute => attribute.NamedArguments)
                    .FirstOrDefault(argument => string.Equals(argument.Key, "Module", StringComparison.Ordinal))
                    .Value.Value as INamedTypeSymbol;
        }

        /// <summary>Whether both run one <c>Map</c> method, which the host maps once for all the groups that share it.</summary>
        public bool HaveSameEndpoints(ITypeSymbol first, ITypeSymbol second) =>
            _AreEqual(first, second)
            || (
                first.FindImplementationForInterfaceMember(map) is { } method
                && _AreEqual(method, second.FindImplementationForInterfaceMember(map))
            );

        public bool IsMapOfGroup(ISymbol symbol) =>
            symbol.ContainingType?.FindImplementationForInterfaceMember(map) is { } implementation
            && _AreEqual(implementation, symbol);

        private bool _IsMapEndpoints(IMethodSymbol method) =>
            string.Equals(method.Name, "MapEndpoints", StringComparison.Ordinal)
            && _AreEqual(method.ContainingAssembly, map.ContainingAssembly);

        private static bool _AreEqual(ISymbol? first, ISymbol? second) =>
            SymbolEqualityComparer.Default.Equals(first, second);
    }
}
