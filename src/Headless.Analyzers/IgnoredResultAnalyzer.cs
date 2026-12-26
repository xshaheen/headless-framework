// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a call whose <c>Result</c>, <c>Result&lt;T&gt;</c>, or email, SMS, or push response nobody reads: a call used
/// as a statement, and a <c>Task&lt;Result&gt;</c> passed on as a plain <c>Task</c>.
/// </summary>
/// <remarks>
/// It runs in every consumer project, on every edit. A project that references none of the types registers no action, and
/// a call that is not reported allocates nothing.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IgnoredResultAnalyzer : DiagnosticAnalyzer
{
    private const string _PassedOn = "passing it on as a plain Task";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.IgnoredResult, DiagnosticDescriptors.IgnoredSendOutcome];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (OutcomeTypes.Find(start.Compilation) is not { } types)
            {
                return;
            }

            start.RegisterOperationAction(
                operation => _AnalyzeStatement(operation, types),
                OperationKind.ExpressionStatement
            );

            start.RegisterOperationAction(operation => _AnalyzeReturn(operation, types), OperationKind.Return);

            start.RegisterOperationAction(operation => _AnalyzeArgument(operation, types), OperationKind.Argument);

            start.RegisterOperationAction(
                operation => _AnalyzeMethodGroup(operation, types),
                OperationKind.DelegateCreation
            );
        });
    }

    /// <summary>Finds a call used as a statement, which includes the body of a lambda or method that returns nothing.</summary>
    private static void _AnalyzeStatement(OperationAnalysisContext context, OutcomeTypes types)
    {
        var expression = ((IExpressionStatementOperation)context.Operation).Operation;

        while (expression is IConditionalAccessOperation access)
        {
            expression = access.WhenNotNull;
        }

        // An assignment has a type too, so only a call or an await counts. That is also why '_ =' stays silent.
        if (expression is IInvocationOperation or IAwaitOperation)
        {
            _AnalyzeValue(context, types, expression, Use.Statement);
        }
    }

    /// <summary>Finds <c>Task&lt;Result&gt;</c> returned as <c>Task</c>, from a lambda, a local function, or a method.</summary>
    private static void _AnalyzeReturn(OperationAnalysisContext context, OutcomeTypes types)
    {
        if (((IReturnOperation)context.Operation).ReturnedValue is { } value && types.IsPlainTask(value.Type))
        {
            _AnalyzeValue(context, types, value, Use.Return);
        }
    }

    /// <summary>
    /// Finds a call whose <c>Task&lt;Result&gt;</c> goes straight into a <c>Task</c> parameter, as in
    /// <c>CancelAsync().Forget()</c>.
    /// </summary>
    private static void _AnalyzeArgument(OperationAnalysisContext context, OutcomeTypes types)
    {
        var value = ((IArgumentOperation)context.Operation).Value;

        if (types.IsPlainTask(value.Type))
        {
            _AnalyzeValue(context, types, value, Use.Argument);
        }
    }

    /// <summary>
    /// Walks from a value that <paramref name="use"/> loses to what produced it, once per arm of a conditional, a
    /// <c>??</c>, or a switch expression, and reports each outcome that nothing else can read.
    /// </summary>
    private static void _AnalyzeValue(OperationAnalysisContext context, OutcomeTypes types, IOperation value, Use use)
    {
        // The outermost node that carries the outcome is the one to report: below it the type can be a task of a task.
        INamedTypeSymbol? outcome = null;
        var dropped = value;

        while (true)
        {
            if (outcome is null && types.GetOutcome(value.Type) is { } found)
            {
                outcome = found;
                dropped = value;
            }

            switch (value)
            {
                case ICoalesceOperation coalesce:
                    _AnalyzeValue(context, types, coalesce.Value, use);
                    _AnalyzeValue(context, types, coalesce.WhenNull, use);
                    return;
                case IConditionalOperation { WhenFalse: { } whenFalse } conditional:
                    _AnalyzeValue(context, types, conditional.WhenTrue, use);
                    _AnalyzeValue(context, types, whenFalse, use);
                    return;
                case ISwitchExpressionOperation switchExpression:
                    foreach (var arm in switchExpression.Arms)
                    {
                        _AnalyzeValue(context, types, arm.Value, use);
                    }

                    return;
            }

            if (_GetInner(value) is not { } inner)
            {
                break;
            }

            value = inner;
        }

        if (outcome is not null && !_IsStillReadable(types, value, dropped, use))
        {
            _Report(context, types, dropped, value, outcome, use is Use.Statement ? "this statement" : _PassedOn);
        }
    }

    /// <summary>What <paramref name="operation"/> hands on unchanged, or <see langword="null"/> when it is the source.</summary>
    private static IOperation? _GetInner(IOperation operation)
    {
        return operation switch
        {
            IAwaitOperation await => await.Operation,
            IConversionOperation { OperatorMethod: null } conversion => conversion.Operand,
            IInvocationOperation { Instance: { } instance } invocation when _IsTaskPlumbing(invocation.TargetMethod) =>
                instance,
            IConditionalAccessOperation access => access.WhenNotNull,
            IConditionalAccessInstanceOperation => _GetReceiver(operation),
            // The variable or member that now holds the value decides whether it can still be read.
            IAssignmentOperation assignment => assignment.Target,
            _ => null,
        };
    }

    /// <summary>The <c>a</c> of <c>a?.WaitAsync(...)</c>, for the placeholder that stands for it after the <c>?</c>.</summary>
    private static IOperation? _GetReceiver(IOperation placeholder)
    {
        for (var child = placeholder; child.Parent is { } parent; child = parent)
        {
            if (parent is IConditionalAccessOperation access && access.WhenNotNull == child)
            {
                return access.Operation;
            }
        }

        return null;
    }

    /// <summary>Finds a method that returns <c>Task&lt;Result&gt;</c> used as a delegate that returns <c>Task</c>.</summary>
    private static void _AnalyzeMethodGroup(OperationAnalysisContext context, OutcomeTypes types)
    {
        if (
            context.Operation is IDelegateCreationOperation { Target: IMethodReferenceOperation reference } creation
            && types.GetOutcome(reference.Method.ReturnType) is { } outcome
            && types.IsPlainTask((creation.Type as INamedTypeSymbol)?.DelegateInvokeMethod?.ReturnType)
        )
        {
            _Report(context, types, reference, reference, outcome, _PassedOn);
        }
    }

    private static void _Report(
        OperationAnalysisContext context,
        OutcomeTypes types,
        IOperation dropped,
        IOperation source,
        INamedTypeSymbol outcome,
        string how
    )
    {
        if (_IsMockCall(dropped, source))
        {
            return;
        }

        var location = dropped.Syntax.GetLocation();
        var typeName = outcome.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        context.ReportDiagnostic(
            types.IsResult(outcome)
                ? Diagnostic.Create(
                    DiagnosticDescriptors.IgnoredResult,
                    location,
                    _GetName(source),
                    typeName,
                    how,
                    outcome.IsGenericType ? "GetValueOrThrow()" : "ThrowIfFailed()"
                )
                : Diagnostic.Create(DiagnosticDescriptors.IgnoredSendOutcome, location, _GetName(source), typeName, how)
        );
    }

    /// <summary>
    /// Whether other code can still read what <paramref name="source"/> holds, or it holds no outcome at all. When in
    /// doubt it can: the rule is an error, so a false report costs more than a miss.
    /// </summary>
    private static bool _IsStillReadable(OutcomeTypes types, IOperation source, IOperation dropped, Use use)
    {
        return source switch
        {
            IInvocationOperation invocation => _ReturnsItsArgument(invocation)
                || (invocation.TargetMethod is { Name: "WhenAny" } method && types.IsPlainTask(method.ContainingType)),
            // The caller still holds a variable, a member, or anything else it passes to a method.
            _ when use is Use.Argument => true,
            IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation => true,
            IDiscardOperation or ILiteralOperation or IDefaultValueOperation or IThrowOperation => true,
            // Nothing below a return runs after it.
            ILocalReferenceOperation or IParameterReferenceOperation => use is Use.Statement
                && _IsReadBelow(source, dropped),
            _ => false,
        };
    }

    /// <summary>
    /// Whether the call hands back a value the caller still holds, as a guard clause such as
    /// <c>Argument.IsNotNull(response)</c> does. A value made by a call in the argument itself is held by nobody.
    /// </summary>
    private static bool _ReturnsItsArgument(IInvocationOperation invocation)
    {
        if (invocation.TargetMethod.OriginalDefinition.ReturnType is not ITypeParameterSymbol returned)
        {
            return false;
        }

        foreach (var argument in invocation.Arguments)
        {
            var type = argument.Parameter?.OriginalDefinition.Type;

            // A guard over a value type takes a T? and returns the T.
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                type = nullable.TypeArguments[0];
            }

            if (!SymbolEqualityComparer.Default.Equals(type, returned))
            {
                continue;
            }

            var value = argument.Value;

            while (value is IConversionOperation conversion)
            {
                value = conversion.Operand;
            }

            return value is not (IInvocationOperation or IAwaitOperation);
        }

        return false;
    }

    /// <summary>Whether the code after <paramref name="dropped"/> uses the variable again.</summary>
    private static bool _IsReadBelow(IOperation source, IOperation dropped)
    {
        var root = dropped;

        while (root.Parent is { } parent)
        {
            root = parent;
        }

        var variable = _GetVariable(source);

        foreach (var operation in root.Descendants())
        {
            if (
                operation.Syntax.SpanStart >= dropped.Syntax.Span.End
                && SymbolEqualityComparer.Default.Equals(_GetVariable(operation), variable)
            )
            {
                return true;
            }
        }

        return false;
    }

    private static ISymbol? _GetVariable(IOperation operation)
    {
        return operation switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            _ => null,
        };
    }

    /// <summary>
    /// Whether the call configures or verifies a substitute, as <c>sender.Received(1).SendAsync(...)</c> and a lambda
    /// passed to <c>When</c> or <c>Received.InOrder</c> do, or a value given to <c>Returns</c>. No operation runs, so its value says nothing.
    /// </summary>
    private static bool _IsMockCall(IOperation dropped, IOperation source)
    {
        if (source is IInvocationOperation { Instance: IInvocationOperation receiver } && _IsMockApi(receiver))
        {
            return true;
        }

        for (var parent = dropped.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IArgumentOperation { Parent: IInvocationOperation call })
            {
                return _IsMockApi(call);
            }
        }

        return false;
    }

    private static bool _IsMockApi(IInvocationOperation invocation)
    {
        var type = invocation.TargetMethod.ContainingType;
        var space = type.ContainingNamespace;

        // Received(Quantity) is in a namespace of its own below the root one.
        while (space is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
        {
            space = space.ContainingNamespace;
        }

        // Substitute.For creates the substitute; a call on what it returns is an ordinary call.
        return space is { Name: "NSubstitute" } && type.Name is not "Substitute";
    }

    private static string _GetName(IOperation source)
    {
        return source switch
        {
            IInvocationOperation invocation => invocation.TargetMethod.Name,
            IMethodReferenceOperation reference => reference.Method.Name,
            _ => source.Syntax.ToString(),
        };
    }

    /// <summary>
    /// Whether the method belongs to the tasks, awaitables, and awaiters of .NET. An application's own
    /// <c>GetResult()</c> or <c>WaitAsync()</c> is a source like any other call.
    /// </summary>
    private static bool _IsTaskPlumbing(IMethodSymbol method)
    {
        return method.Name is "ConfigureAwait" or "WaitAsync" or "AsTask" or "GetAwaiter" or "GetResult"
            && (
                _IsSystemNamespace(method.ContainingNamespace, "Threading", "Tasks")
                || _IsSystemNamespace(method.ContainingNamespace, "Runtime", "CompilerServices")
            );
    }

    /// <summary>Whether the namespace is <c>System.{middle}.{last}</c>, compared without building its name.</summary>
    private static bool _IsSystemNamespace(INamespaceSymbol space, string middle, string last)
    {
        return string.Equals(space.Name, last, StringComparison.Ordinal)
            && space.ContainingNamespace is { } parent
            && string.Equals(parent.Name, middle, StringComparison.Ordinal)
            && parent.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };
    }

    /// <summary>How the code loses the value.</summary>
    private enum Use
    {
        Statement,
        Return,
        Argument,
    }
}
