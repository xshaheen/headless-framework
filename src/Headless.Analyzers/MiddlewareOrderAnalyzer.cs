// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a middleware added before another one that has to see the request first, for the pairs whose wrong order always
/// gives some request the application asks for a wrong answer.
/// </summary>
/// <remarks>
/// <para>
/// A pair that some configuration makes right is not here. Authorization may run before authentication, because a policy
/// that names its schemes signs the caller in itself. Idempotency may run before both, because its key may come from
/// something other than the user.
/// </para>
/// <para>
/// The rule compares calls on one builder in one method body, lambda, or local function, in the order they are written. A
/// lambda is another pipeline, as in <c>Map</c> or <c>UseWhen</c>. Two calls are compared only when the later one never
/// runs without the earlier one having been reached, so branches that exclude each other report nothing.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MiddlewareOrderAnalyzer : DiagnosticAnalyzer
{
    private const string _AspNetCore = "Microsoft.AspNetCore.Builder.";

    private static readonly Middleware _Authentication = new(
        "UseAuthentication",
        _AspNetCore + "AuthAppBuilderExtensions"
    );
    private static readonly Middleware _Compression = new(
        "UseResponseCompression",
        _AspNetCore + "ResponseCompressionBuilderExtensions"
    );

    // Without an argument, UseCors() reads the policy of each endpoint, so the cached endpoints may have none.
    private static readonly Middleware _Cors = new(
        "UseCors",
        _AspNetCore + "CorsMiddlewareExtensions",
        needsArgument: true
    );
    private static readonly Middleware _Idempotency = new(
        "UseHeadlessHttpIdempotency",
        "Headless.Idempotency.HttpIdempotencyApplicationBuilderExtensions"
    );
    private static readonly Middleware _OutputCache = new(
        "UseOutputCache",
        _AspNetCore + "OutputCacheApplicationBuilderExtensions"
    );
    private static readonly Middleware _ResponseCaching = new(
        "UseResponseCaching",
        _AspNetCore + "ResponseCachingExtensions"
    );
    private static readonly Middleware _Tenancy = new("UseHeadlessTenancy", "Headless.Api.SetupApiTenancy");

    private static readonly ImmutableDictionary<string, Rule> _RulesByMistake = new[]
    {
        new Rule(_Tenancy, _Authentication, "no request gets the tenant of its user"),
        new Rule(_ResponseCaching, _Cors, "a response from the cache has no CORS headers"),
        new Rule(_OutputCache, _Cors, "a response from the cache has no CORS headers"),
        new Rule(_Idempotency, _Compression, "a retry gets the encoding that the first request accepted"),
    }.ToImmutableDictionary(rule => rule.Mistake.Name, StringComparer.Ordinal);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.MiddlewareOrder];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static startContext =>
        {
            if (startContext.Compilation.GetTypeByMetadataName(_AspNetCore + "IApplicationBuilder") is { } builder)
            {
                startContext.RegisterOperationAction(
                    operationContext => _Analyze(operationContext, builder),
                    OperationKind.Invocation
                );
            }
        });
    }

    private static void _Analyze(OperationAnalysisContext context, INamedTypeSymbol builderType)
    {
        var call = (IInvocationOperation)context.Operation;

        if (
            !_RulesByMistake.TryGetValue(call.TargetMethod.Name, out var rule)
            || !rule.Mistake.IsCalledBy(call)
            || _PipelineOf(call, builderType) is not { } pipeline
        )
        {
            return;
        }

        var (body, member) = _BodiesAround(call);
        var branches = _BranchesAround(call, body);

        var firsts = member
            .Descendants()
            .OfType<IInvocationOperation>()
            .Where(other => rule.First.HasNameOf(other) && rule.First.IsCalledBy(other))
            .ToList();

        if (firsts.Exists(first => _MayRunBefore(first, call, body, pipeline, builderType)))
        {
            return;
        }

        var isBroken = firsts.Exists(first =>
            rule.First.AppliesToEveryRequest(first)
            && _IsWrittenBefore(call, first)
            && ReferenceEquals(_BodiesAround(first).Body, body)
            && SymbolEqualityComparer.Default.Equals(_PipelineOf(first, builderType), pipeline)
            && _StartsWith(_BranchesAround(first, body), branches)
            && !_IsReplacedBetween(body, pipeline, call, first, builderType)
        );

        if (isBroken)
        {
            context.ReportDiagnostic(
                Diagnostic.Create(
                    DiagnosticDescriptors.MiddlewareOrder,
                    call.Syntax.GetLocation(),
                    rule.Mistake.Name,
                    rule.First.Name,
                    rule.Consequence
                )
            );
        }
    }

    /// <summary>
    /// Whether a request may already have passed the first call, also under a condition or through a <c>UseCors()</c> that
    /// applies the default policy. A call in a body around this one counts, because a branch continues the pipeline it
    /// leaves; a call in a sibling body, or on another builder, adds to a pipeline this request never enters.
    /// </summary>
    private static bool _MayRunBefore(
        IInvocationOperation first,
        IInvocationOperation call,
        IOperation body,
        ISymbol pipeline,
        INamedTypeSymbol builderType
    )
    {
        if (!_IsWrittenBefore(first, call))
        {
            return false;
        }

        var firstBody = _BodiesAround(first).Body;

        if (_ExcludeEachOther(first, call, firstBody))
        {
            return false;
        }

        if (!ReferenceEquals(firstBody, body))
        {
            return _IsAround(firstBody, body);
        }

        // A builder that no variable names may be this one.
        return _PipelineOf(first, builderType) is not { } other
            || (
                SymbolEqualityComparer.Default.Equals(other, pipeline)
                && !_IsReplacedBetween(body, pipeline, first, call, builderType)
            );
    }

    private static bool _IsAround(IOperation outer, IOperation inner)
    {
        for (var parent = inner.Parent; parent is not null; parent = parent.Parent)
        {
            if (ReferenceEquals(parent, outer))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The variable that holds the builder the call, or the fluent chain it is part of, starts from.</summary>
    private static ISymbol? _PipelineOf(IInvocationOperation call, INamedTypeSymbol builderType) =>
        _PipelineOf(_ReceiverOf(call), builderType);

    private static ISymbol? _PipelineOf(IOperation? receiver, INamedTypeSymbol builderType)
    {
        // An extension method that takes a builder and returns one continues the same pipeline.
        while (
            receiver is IInvocationOperation inner
            && _IsBuilder(inner.Type, builderType)
            && (inner.TargetMethod.IsExtensionMethod || inner.TargetMethod.ContainingType.ContainingType is not null)
            && _ReceiverOf(inner) is { } next
            && _IsBuilder(next.Type, builderType)
        )
        {
            receiver = next;
        }

        return receiver switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFieldReferenceOperation { Instance: null or IInstanceReferenceOperation } field => field.Field,
            IPropertyReferenceOperation { Instance: null or IInstanceReferenceOperation } property => property.Property,
            _ => null,
        };
    }

    private static IOperation? _ReceiverOf(IInvocationOperation call)
    {
        var receiver = call.Instance
            ?? call.Arguments.FirstOrDefault(argument => argument.Parameter is { Ordinal: 0 })?.Value;

        return _WithoutConversions(receiver);
    }

    private static IOperation? _WithoutConversions(IOperation? operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    private static bool _IsBuilder(ITypeSymbol? type, INamedTypeSymbol builderType) =>
        SymbolEqualityComparer.Default.Equals(type, builderType)
        || type?.AllInterfaces.Contains(builderType, SymbolEqualityComparer.Default) is true;

    /// <summary>The body that adds the middleware, and the body of the whole member around it.</summary>
    private static (IOperation Body, IOperation Member) _BodiesAround(IOperation operation)
    {
        IOperation? body = null;
        var member = operation;

        while (member.Parent is { } parent)
        {
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                body ??= parent;
            }

            member = parent;
        }

        return (body ?? member, member);
    }

    /// <summary>The parts of conditions, loops, and handlers around the operation, from the outside in.</summary>
    private static List<IOperation> _BranchesAround(IOperation operation, IOperation body)
    {
        var branches = new List<IOperation>();

        for (
            var (current, parent) = (operation, operation.Parent);
            parent is not null && !ReferenceEquals(current, body);
            (current, parent) = (parent, parent.Parent)
        )
        {
            var branch = parent switch
            {
                IConditionalOperation conditional when !ReferenceEquals(current, conditional.Condition) => current,
                IBinaryOperation binary when ReferenceEquals(current, binary.RightOperand) => current,
                // Its statements run together and have no block around them.
                ISwitchCaseOperation => parent,
                ISwitchExpressionArmOperation
                or ILoopOperation
                or ICoalesceOperation
                or IConditionalAccessOperation
                or ICatchClauseOperation => current,
                _ => null,
            };

            if (branch is not null)
            {
                branches.Insert(0, branch);
            }
        }

        return branches;
    }

    private static bool _StartsWith(List<IOperation> branches, List<IOperation> outer) =>
        branches.Count >= outer.Count && outer.Zip(branches, ReferenceEquals).All(same => same);

    /// <summary>
    /// Whether one run of the body reaches at most one of the two, the first in one branch of a condition or a switch and
    /// the second, written after it, in another.
    /// </summary>
    private static bool _ExcludeEachOther(IOperation first, IOperation second, IOperation body)
    {
        var excludeEachOther = false;

        for (
            var (current, parent) = (first, first.Parent);
            parent is not null && !ReferenceEquals(current, body);
            (current, parent) = (parent, parent.Parent)
        )
        {
            if (excludeEachOther)
            {
                // A later round of a loop may take the other branch.
                if (parent is ILoopOperation)
                {
                    return false;
                }

                continue;
            }

            if (ReferenceEquals(parent, second))
            {
                return false;
            }

            if (!_IsAround(parent, second))
            {
                continue;
            }

            excludeEachOther = parent switch
            {
                IConditionalOperation conditional => !ReferenceEquals(current, conditional.Condition),
                ISwitchOperation => current is ISwitchCaseOperation && !_JumpsToAnotherCase(current),
                ISwitchExpressionOperation => current is ISwitchExpressionArmOperation,
                _ => false,
            };

            if (!excludeEachOther)
            {
                return false;
            }
        }

        return excludeEachOther;
    }

    private static bool _JumpsToAnotherCase(IOperation switchCase) =>
        switchCase.Descendants().Any(operation => operation is IBranchOperation { BranchKind: BranchKind.GoTo });

    /// <summary>
    /// Whether the variable gets another builder after the first call and before the second. A call that takes the builder
    /// and returns it, as in <c>app = app.UseRouting()</c>, continues the same pipeline. An assignment around the second
    /// call writes the variable only after that call.
    /// </summary>
    private static bool _IsReplacedBetween(
        IOperation body,
        ISymbol pipeline,
        IOperation start,
        IOperation end,
        INamedTypeSymbol builderType
    ) =>
        body.Descendants()
            .OfType<IAssignmentOperation>()
            .Any(assignment =>
                assignment.Syntax.SpanStart > start.Syntax.SpanStart
                && assignment.Syntax.SpanStart < end.Syntax.Span.End
                && !_IsAround(assignment, end)
                && SymbolEqualityComparer.Default.Equals(_SymbolOf(assignment.Target), pipeline)
                && !SymbolEqualityComparer.Default.Equals(
                    _PipelineOf(_WithoutConversions(assignment.Value), builderType),
                    pipeline
                )
            );

    private static ISymbol? _SymbolOf(IOperation target) =>
        target switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IMemberReferenceOperation member => member.Member,
            _ => null,
        };

    // In a fluent chain, the call that runs first is the inner one, which starts where the outer one does and ends earlier.
    private static bool _IsWrittenBefore(IOperation first, IOperation second) =>
        first.Syntax.Span.End < second.Syntax.Span.End;

    /// <summary>A middleware as the call that adds it.</summary>
    private sealed class Middleware(string name, string type, bool needsArgument = false)
    {
        public string Name { get; } = name;

        public bool HasNameOf(IInvocationOperation call) =>
            string.Equals(call.TargetMethod.Name, Name, StringComparison.Ordinal);

        public bool IsCalledBy(IInvocationOperation call)
        {
            // A member of an extension block belongs to a type nested in the class that declares the block.
            var declaring = call.TargetMethod.ContainingType;
            declaring = declaring.ContainingType ?? declaring;

            return string.Equals(declaring.ToDisplayString(), type, StringComparison.Ordinal);
        }

        public bool AppliesToEveryRequest(IInvocationOperation call) =>
            !needsArgument || call.Arguments.Any(argument => argument.Parameter is { Ordinal: > 0 });
    }

    /// <summary>A pair of middlewares in the order that is never right.</summary>
    private sealed class Rule(Middleware mistake, Middleware first, string consequence)
    {
        /// <summary>The middleware that was added too early.</summary>
        public Middleware Mistake { get; } = mistake;

        /// <summary>The middleware that has to come first.</summary>
        public Middleware First { get; } = first;

        public string Consequence { get; } = consequence;
    }
}
