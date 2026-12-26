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
        if (expression is not (IInvocationOperation or IAwaitOperation))
        {
            return;
        }

        if (types.GetOutcome(expression.Type) is { } outcome)
        {
            if (!_ReturnsItsArgument(expression) && !_IsStillReadable(expression))
            {
                _Report(context, types, expression, outcome, "this statement");
            }
        }
        else if (expression is IAwaitOperation { Operation: var awaited } && types.IsPlainTask(awaited.Type))
        {
            _AnalyzePlainTask(context, types, awaited);
        }
    }

    /// <summary>Finds <c>Task&lt;Result&gt;</c> returned as <c>Task</c>, from a lambda, a local function, or a method.</summary>
    private static void _AnalyzeReturn(OperationAnalysisContext context, OutcomeTypes types)
    {
        if (((IReturnOperation)context.Operation).ReturnedValue is { } value && types.IsPlainTask(value.Type))
        {
            _AnalyzePlainTask(context, types, value);
        }
    }

    /// <summary>
    /// Finds a call whose <c>Task&lt;Result&gt;</c> goes straight into a <c>Task</c> parameter, as in
    /// <c>CancelAsync().Forget()</c>. A variable stays silent, because the caller can still read it.
    /// </summary>
    private static void _AnalyzeArgument(OperationAnalysisContext context, OutcomeTypes types)
    {
        if (
            ((IArgumentOperation)context.Operation).Value is IConversionOperation conversion
            && types.IsPlainTask(conversion.Type)
            && types.GetOutcome(conversion.Operand.Type) is { } outcome
            && _GetSource(conversion.Operand) is IInvocationOperation
        )
        {
            _Report(context, types, conversion.Operand, outcome, _PassedOn);
        }
    }

    private static void _AnalyzePlainTask(OperationAnalysisContext context, OutcomeTypes types, IOperation value)
    {
        if (types.GetOutcome(value.Type) is { } outcome)
        {
            _Report(context, types, value, outcome, _PassedOn);
            return;
        }

        switch (value)
        {
            // Arms with no common type are converted one by one, inside a conversion of the whole expression.
            case IConversionOperation conversion:
                _AnalyzePlainTask(context, types, conversion.Operand);
                break;
            case ICoalesceOperation coalesce:
                _AnalyzePlainTask(context, types, coalesce.Value);
                _AnalyzePlainTask(context, types, coalesce.WhenNull);
                break;
            case IConditionalOperation { WhenFalse: { } whenFalse } conditional:
                _AnalyzePlainTask(context, types, conditional.WhenTrue);
                _AnalyzePlainTask(context, types, whenFalse);
                break;
            case ISwitchExpressionOperation switchExpression:
                foreach (var arm in switchExpression.Arms)
                {
                    _AnalyzePlainTask(context, types, arm.Value);
                }

                break;
        }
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
            _Report(context, types, reference, outcome, _PassedOn);
        }
    }

    private static void _Report(
        OperationAnalysisContext context,
        OutcomeTypes types,
        IOperation dropped,
        INamedTypeSymbol outcome,
        string how
    )
    {
        if (_IsMockCall(dropped))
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
                    _GetSourceName(dropped),
                    typeName,
                    how,
                    outcome.IsGenericType ? "GetValueOrThrow()" : "ThrowIfFailed()"
                )
                : Diagnostic.Create(
                    DiagnosticDescriptors.IgnoredSendOutcome,
                    location,
                    _GetSourceName(dropped),
                    typeName,
                    how
                )
        );
    }

    /// <summary>
    /// Whether the call hands back a value the caller still holds, as a guard clause such as
    /// <c>Argument.IsNotNull(response)</c> does. A value made by a call in the argument itself is held by nobody.
    /// </summary>
    private static bool _ReturnsItsArgument(IOperation expression)
    {
        if (
            expression is not IInvocationOperation invocation
            || invocation.TargetMethod.OriginalDefinition.ReturnType is not ITypeParameterSymbol returned
        )
        {
            return false;
        }

        foreach (var argument in invocation.Arguments)
        {
            if (SymbolEqualityComparer.Default.Equals(argument.Parameter?.OriginalDefinition.Type, returned))
            {
                return argument.Value is not (IInvocationOperation or IAwaitOperation);
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the statement only waits for a task that other code can still read: one held in a member, one in a
    /// variable that is used again below, or the tasks given to <c>Task.WhenAny</c>.
    /// </summary>
    private static bool _IsStillReadable(IOperation expression)
    {
        var source = _GetSource(expression);

        switch (source)
        {
            case IFieldReferenceOperation or IPropertyReferenceOperation:
                return true;
            case IInvocationOperation { TargetMethod: { Name: "WhenAny", ContainingType.Name: "Task" } }:
                return true;
            case ILocalReferenceOperation or IParameterReferenceOperation:
                break;
            default:
                return false;
        }

        var root = expression;

        while (root.Parent is { } parent)
        {
            root = parent;
        }

        var variable = _GetVariable(source);

        foreach (var operation in root.Descendants())
        {
            if (
                operation.Syntax.SpanStart >= expression.Syntax.Span.End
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
    private static bool _IsMockCall(IOperation dropped)
    {
        if (
            _GetSource(dropped) is IInvocationOperation { Instance: IInvocationOperation receiver }
            && _IsMockApi(receiver)
        )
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

    /// <summary>The name of what produced the outcome.</summary>
    private static string _GetSourceName(IOperation operation)
    {
        return _GetSource(operation) switch
        {
            IInvocationOperation invocation => invocation.TargetMethod.Name,
            IMethodReferenceOperation reference => reference.Method.Name,
            var source => source.Syntax.ToString(),
        };
    }

    /// <summary>What produced the outcome, without the task plumbing around it.</summary>
    private static IOperation _GetSource(IOperation operation)
    {
        while (true)
        {
            switch (operation)
            {
                case IAwaitOperation await:
                    operation = await.Operation;
                    break;
                case IInvocationOperation { Instance: { } instance } invocation when _IsTaskPlumbing(invocation):
                    operation = instance;
                    break;
                case IConditionalAccessOperation access:
                    operation = access.WhenNotNull;
                    break;
                default:
                    return operation;
            }
        }
    }

    private static bool _IsTaskPlumbing(IInvocationOperation invocation)
    {
        return invocation.TargetMethod.Name
            is "ConfigureAwait"
                or "WaitAsync"
                or "AsTask"
                or "GetAwaiter"
                or "GetResult";
    }
}
