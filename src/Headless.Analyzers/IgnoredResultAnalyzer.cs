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
        if (
            expression is IInvocationOperation or IAwaitOperation
            && types.GetOutcome(expression.Type) is { } outcome
            && !_ReturnsItsArgument(expression)
        )
        {
            _Report(context, types, expression, outcome, "this statement");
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

    private static void _AnalyzePlainTask(OperationAnalysisContext context, OutcomeTypes types, IOperation value)
    {
        switch (value)
        {
            case IConversionOperation conversion when types.GetOutcome(conversion.Operand.Type) is { } outcome:
                _Report(context, types, conversion.Operand, outcome, _PassedOn);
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
    /// Whether the call hands back the value it was given, as a guard clause such as <c>Argument.IsNotNull(response)</c>
    /// does. The caller still holds that value, so nothing is dropped.
    /// </summary>
    private static bool _ReturnsItsArgument(IOperation expression)
    {
        if (
            expression is not IInvocationOperation invocation
            || invocation.TargetMethod.OriginalDefinition is not { ReturnType: ITypeParameterSymbol returned } method
        )
        {
            return false;
        }

        foreach (var parameter in method.Parameters)
        {
            if (SymbolEqualityComparer.Default.Equals(parameter.Type, returned))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the call configures or verifies a substitute, as <c>sender.Received(1).SendAsync(...)</c> and a lambda
    /// passed to <c>When</c> or <c>Received.InOrder</c> do. No operation runs, so its value says nothing.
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
            if (parent is IArgumentOperation { Value: IDelegateCreationOperation, Parent: IInvocationOperation call })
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
