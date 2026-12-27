// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports an endpoint handler that returns a <c>Result</c> or a <c>Result&lt;T&gt;</c>, awaited or not, at the ASP.NET
/// Core <c>Map*</c> call that receives it.
/// </summary>
/// <remarks>
/// The return type is read from the lambda, the method group, or the delegate type in the call. A handler held in a
/// variable of type <see cref="Delegate"/> has none, so it is not checked. A project without ASP.NET Core or without
/// <c>Headless.Primitives</c> registers no action.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RawResultEndpointAnalyzer : DiagnosticAnalyzer
{
    private const string _MapExtensionsTypeName = "Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions";

    // The MapFallback overloads that take a RequestDelegate live in a class of their own.
    private const string _FallbackMapExtensionsTypeName =
        "Microsoft.AspNetCore.Builder.FallbackEndpointRouteBuilderExtensions";

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.RawResultEndpoint];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static startContext =>
        {
            if (KnownTypes.Create(startContext.Compilation) is { } types)
            {
                startContext.RegisterOperationAction(
                    operationContext => _AnalyzeInvocation(operationContext, types),
                    OperationKind.Invocation
                );
            }
        });
    }

    private static void _AnalyzeInvocation(OperationAnalysisContext context, KnownTypes types)
    {
        var invocation = (IInvocationOperation)context.Operation;

        var declaringType = invocation.TargetMethod.ContainingType;

        if (!_Is(declaringType, types.MapExtensions) && !_Is(declaringType, types.FallbackMapExtensions))
        {
            return;
        }

        foreach (var argument in invocation.Arguments)
        {
            if (_Is(argument.Parameter?.Type, types.Delegate) || _Is(argument.Parameter?.Type, types.RequestDelegate))
            {
                _AnalyzeHandler(context, _Unwrap(argument.Value), types);
            }
        }
    }

    private static void _AnalyzeHandler(OperationAnalysisContext context, IOperation handler, KnownTypes types)
    {
        if (handler is IAnonymousFunctionOperation lambda && _ReportReturnedExpressions(context, lambda, types))
        {
            return;
        }

        var returnType = handler switch
        {
            IAnonymousFunctionOperation function => function.Symbol.ReturnType,
            IMethodReferenceOperation method => method.Method.ReturnType,
            _ => (handler.Type as INamedTypeSymbol)?.DelegateInvokeMethod?.ReturnType,
        };

        if (types.FindRawResult(returnType) is { } result)
        {
            _Report(context, handler.Syntax, result);
        }
    }

    // The expressions say more than the lambda's return type. ASP.NET Core takes a lambda whose only parameter is the
    // HttpContext as a RequestDelegate, which returns a plain Task and drops the result, and a lambda can declare object.
    private static bool _ReportReturnedExpressions(
        OperationAnalysisContext context,
        IAnonymousFunctionOperation lambda,
        KnownTypes types
    )
    {
        if (lambda.Syntax is not AnonymousFunctionExpressionSyntax syntax || lambda.SemanticModel is not { } model)
        {
            return false;
        }

        // C# gives an assignment the type of its value, but in a lambda that returns nothing it is a statement, and
        // '_ =' is the documented way to drop a result on purpose.
        if (_IsAssignment(syntax.ExpressionBody) && types.IsNothing(lambda.Symbol.ReturnType))
        {
            return false;
        }

        var reported = false;

        foreach (var expression in _ReturnedExpressions(syntax))
        {
            // The application's own conversion operator already turned the result into something else.
            if (model.GetConversion(expression, context.CancellationToken).IsUserDefined)
            {
                continue;
            }

            if (types.FindRawResult(model.GetTypeInfo(expression, context.CancellationToken).Type) is { } result)
            {
                _Report(context, expression, result);
                reported = true;
            }
        }

        return reported;
    }

    private static bool _IsAssignment(ExpressionSyntax? expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return expression is AssignmentExpressionSyntax;
    }

    private static IEnumerable<ExpressionSyntax> _ReturnedExpressions(AnonymousFunctionExpressionSyntax lambda)
    {
        if (lambda.ExpressionBody is { } body)
        {
            return [body];
        }

        // A function nested in the handler returns to the handler, not to the client.
        return lambda
            .Block!.DescendantNodes(static node =>
                node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
            )
            .OfType<ReturnStatementSyntax>()
            .Select(static statement => statement.Expression)
            .OfType<ExpressionSyntax>();
    }

    private static IOperation _Unwrap(IOperation value)
    {
        while (true)
        {
            switch (value)
            {
                case IConversionOperation conversion:
                    value = conversion.Operand;
                    break;
                case IDelegateCreationOperation creation:
                    value = creation.Target;
                    break;
                default:
                    return value;
            }
        }
    }

    private static void _Report(OperationAnalysisContext context, SyntaxNode syntax, ITypeSymbol result) =>
        context.ReportDiagnostic(
            Diagnostic.Create(
                DiagnosticDescriptors.RawResultEndpoint,
                syntax.GetLocation(),
                result.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
            )
        );

    private static bool _Is(ITypeSymbol? type, INamedTypeSymbol? known) =>
        known is not null && SymbolEqualityComparer.Default.Equals(type?.OriginalDefinition, known);

    private sealed class KnownTypes(
        INamedTypeSymbol mapExtensions,
        INamedTypeSymbol? fallbackMapExtensions,
        INamedTypeSymbol @delegate,
        INamedTypeSymbol? requestDelegate,
        INamedTypeSymbol? result,
        INamedTypeSymbol? resultOfT,
        INamedTypeSymbol? plainTask,
        INamedTypeSymbol? taskOfT,
        INamedTypeSymbol? valueTaskOfT,
        INamedTypeSymbol? plainValueTask
    )
    {
        public INamedTypeSymbol MapExtensions { get; } = mapExtensions;

        public INamedTypeSymbol? FallbackMapExtensions { get; } = fallbackMapExtensions;

        public INamedTypeSymbol Delegate { get; } = @delegate;

        public INamedTypeSymbol? RequestDelegate { get; } = requestDelegate;

        public static KnownTypes? Create(Compilation compilation)
        {
            var mapExtensions = compilation.GetTypeByMetadataName(_MapExtensionsTypeName);
            var @delegate = compilation.GetTypeByMetadataName("System.Delegate");

            // ASP.NET Core first, so a project without it does not look up the result types.
            if (mapExtensions is null || @delegate is null)
            {
                return null;
            }

            var result = compilation.GetTypeByMetadataName("Headless.Primitives.Result");
            var resultOfT = compilation.GetTypeByMetadataName("Headless.Primitives.Result`1");

            if (result is null && resultOfT is null)
            {
                return null;
            }

            return new KnownTypes(
                mapExtensions,
                compilation.GetTypeByMetadataName(_FallbackMapExtensionsTypeName),
                @delegate,
                compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Http.RequestDelegate"),
                result,
                resultOfT,
                compilation.GetTypeByMetadataName("System.Threading.Tasks.Task"),
                compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1"),
                compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1"),
                compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask")
            );
        }

        /// <summary>Whether a function that returns <paramref name="type"/> gives its caller no value.</summary>
        public bool IsNothing(ITypeSymbol type) =>
            type.SpecialType is SpecialType.System_Void || _Is(type, plainTask) || _Is(type, plainValueTask);

        /// <summary>Returns the raw result <paramref name="type"/> is, or holds as a task or a nullable value.</summary>
        public ITypeSymbol? FindRawResult(ITypeSymbol? type)
        {
            while (
                type is INamedTypeSymbol named
                && (
                    _Is(named, taskOfT)
                    || _Is(named, valueTaskOfT)
                    || named.OriginalDefinition.SpecialType is SpecialType.System_Nullable_T
                )
            )
            {
                type = named.TypeArguments[0];
            }

            return type is INamedTypeSymbol candidate && (_Is(candidate, result) || _Is(candidate, resultOfT))
                ? candidate
                : null;
        }
    }
}
