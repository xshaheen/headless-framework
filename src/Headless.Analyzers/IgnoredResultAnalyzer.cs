// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a call whose <c>[MustUse]</c> return value nobody reads: a call used as a statement, and a
/// <c>Task&lt;T&gt;</c> passed on as a plain <c>Task</c>.
/// </summary>
/// <remarks>
/// It runs in every consumer project, on every edit. A project that does not reference <c>MustUseAttribute</c>
/// registers no action, and a call that is not reported allocates nothing after its first symbol lookup.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IgnoredResultAnalyzer : DiagnosticAnalyzer
{
    private const string _PassedOn = "passing it on as a plain Task";
    private const string _DefaultGuidance = "use the returned value";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.IgnoredResult];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (MustUseSymbols.Find(start.Compilation) is not { } symbols)
            {
                return;
            }

            start.RegisterOperationAction(
                operation => _AnalyzeStatement(operation, symbols),
                OperationKind.ExpressionStatement
            );

            start.RegisterOperationAction(operation => _AnalyzeReturn(operation, symbols), OperationKind.Return);

            start.RegisterOperationAction(operation => _AnalyzeArgument(operation, symbols), OperationKind.Argument);

            start.RegisterOperationAction(
                operation => _AnalyzeMethodGroup(operation, symbols),
                OperationKind.DelegateCreation
            );
        });
    }

    /// <summary>Finds a call used as a statement, which includes the body of a lambda or method that returns nothing.</summary>
    private static void _AnalyzeStatement(OperationAnalysisContext context, MustUseSymbols symbols)
    {
        var expression = ((IExpressionStatementOperation)context.Operation).Operation;

        while (expression is IConditionalAccessOperation access)
        {
            expression = access.WhenNotNull;
        }

        // An assignment has a type too, so only a call or an await counts. That is also why '_ =' stays silent.
        if (expression is IInvocationOperation or IAwaitOperation)
        {
            _AnalyzeValue(context, symbols, expression, Use.Statement);
        }
    }

    /// <summary>Finds <c>Task&lt;T&gt;</c> returned as <c>Task</c>, from a lambda, a local function, or a method.</summary>
    private static void _AnalyzeReturn(OperationAnalysisContext context, MustUseSymbols symbols)
    {
        if (((IReturnOperation)context.Operation).ReturnedValue is { } value && symbols.IsPlainTask(value.Type))
        {
            _AnalyzeValue(context, symbols, value, Use.Return);
        }
    }

    /// <summary>
    /// Finds a call whose <c>Task&lt;T&gt;</c> goes straight into a <c>Task</c> parameter, as in
    /// <c>CancelAsync().Forget()</c>.
    /// </summary>
    private static void _AnalyzeArgument(OperationAnalysisContext context, MustUseSymbols symbols)
    {
        var value = ((IArgumentOperation)context.Operation).Value;

        if (symbols.IsPlainTask(value.Type))
        {
            _AnalyzeValue(context, symbols, value, Use.Argument);
        }
    }

    /// <summary>
    /// Walks from a value that <paramref name="use"/> loses to what produced it, once per arm of a conditional, a
    /// <c>??</c>, or a switch expression, and reports each marked value that nothing else can read.
    /// </summary>
    private static void _AnalyzeValue(
        OperationAnalysisContext context,
        MustUseSymbols symbols,
        IOperation value,
        Use use
    )
    {
        // The outermost node that carries a [MustUse] type is the one to report: below it the type can be a task of a task.
        var entry = value;
        ITypeSymbol? typeOutcome = null;
        MustUseMark typeMark = default;
        var dropped = value;

        while (true)
        {
            if (typeOutcome is null && symbols.TryGetTypeMustUse(value.Type, out var foundType, out var foundMark))
            {
                typeOutcome = foundType;
                typeMark = foundMark;
                dropped = value;
            }

            switch (value)
            {
                case ICoalesceOperation coalesce:
                    _AnalyzeValue(context, symbols, coalesce.Value, use);
                    _AnalyzeValue(context, symbols, coalesce.WhenNull, use);
                    return;
                case IConditionalOperation { WhenFalse: { } whenFalse } conditional:
                    _AnalyzeValue(context, symbols, conditional.WhenTrue, use);
                    _AnalyzeValue(context, symbols, whenFalse, use);
                    return;
                case ISwitchExpressionOperation switchExpression:
                    foreach (var arm in switchExpression.Arms)
                    {
                        _AnalyzeValue(context, symbols, arm.Value, use);
                    }

                    return;
            }

            if (_GetInner(value) is not { } inner)
            {
                break;
            }

            value = inner;
        }

        if (value is IInvocationOperation invocation)
        {
            var methodMark = symbols.GetMethodMark(invocation.TargetMethod, invocation.Instance?.Type);

            if (
                methodMark.IsRequired && symbols.UnwrapValueType(invocation.TargetMethod.ReturnType) is { } returnedType
            )
            {
                _Report(
                    context,
                    typeOutcome is not null ? dropped : entry,
                    value,
                    typeOutcome ?? returnedType,
                    methodMark.Guidance ?? typeMark.Guidance,
                    use is Use.Statement ? "this statement" : _PassedOn
                );

                return;
            }
        }

        if (typeOutcome is not null && !_IsStillReadable(symbols, value, dropped, use))
        {
            _Report(
                context,
                dropped,
                value,
                typeOutcome,
                typeMark.Guidance,
                use is Use.Statement ? "this statement" : _PassedOn
            );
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

    /// <summary>Finds a method that returns <c>Task&lt;T&gt;</c> used as a delegate that returns <c>Task</c>.</summary>
    private static void _AnalyzeMethodGroup(OperationAnalysisContext context, MustUseSymbols symbols)
    {
        if (
            context.Operation is not IDelegateCreationOperation { Target: IMethodReferenceOperation reference } creation
            || !symbols.IsPlainTask((creation.Type as INamedTypeSymbol)?.DelegateInvokeMethod?.ReturnType)
        )
        {
            return;
        }

        var method = reference.Method;
        var methodMark = symbols.GetMethodMark(method, reference.Instance?.Type);
        var hasTypeMark = symbols.TryGetTypeMustUse(method.ReturnType, out var typeOutcome, out var typeMark);

        if (methodMark.IsRequired && symbols.UnwrapValueType(method.ReturnType) is { } returnedType)
        {
            _Report(
                context,
                reference,
                reference,
                typeOutcome ?? returnedType,
                methodMark.Guidance ?? typeMark.Guidance,
                _PassedOn
            );

            return;
        }

        if (hasTypeMark && typeOutcome is not null)
        {
            _Report(context, reference, reference, typeOutcome, typeMark.Guidance, _PassedOn);
        }
    }

    private static void _Report(
        OperationAnalysisContext context,
        IOperation dropped,
        IOperation source,
        ITypeSymbol outcome,
        string? guidance,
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
            Diagnostic.Create(
                DiagnosticDescriptors.IgnoredResult,
                location,
                _GetName(source),
                typeName,
                how,
                _FormatGuidance(guidance)
            )
        );
    }

    private static string _FormatGuidance(string? guidance)
    {
        if (string.IsNullOrWhiteSpace(guidance))
        {
            return _DefaultGuidance;
        }

        var trimmed = guidance!.Trim().TrimEnd('.');

        return trimmed.Length == 0 ? _DefaultGuidance : trimmed;
    }

    /// <summary>
    /// Whether other code can still read what <paramref name="source"/> holds, or it holds no outcome at all. When in
    /// doubt it can: the rule is an error, so a false report costs more than a miss.
    /// </summary>
    private static bool _IsStillReadable(MustUseSymbols symbols, IOperation source, IOperation dropped, Use use)
    {
        return source switch
        {
            IInvocationOperation invocation => _ReturnsItsArgument(invocation)
                || (
                    invocation.TargetMethod is { Name: "WhenAny" } method && symbols.IsPlainTask(method.ContainingType)
                ),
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
