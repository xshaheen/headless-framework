// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a direct call or reference to the <c>Map</c> method of an endpoint group, which maps the group without the record that keeps
/// <c>MapEndpoints()</c> from mapping it again outside the route group's policy.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DirectEndpointGroupMapAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.DirectEndpointGroupMap];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static startContext =>
        {
            var groupInterface = startContext.Compilation.GetTypeByMetadataName("Headless.Api.IEndpointGroup");
            if (groupInterface?.GetMembers("Map").OfType<IMethodSymbol>().FirstOrDefault() is { } map)
            {
                startContext.RegisterOperationAction(
                    operationContext => _Analyze(operationContext, map),
                    OperationKind.Invocation,
                    OperationKind.MethodReference
                );
            }
        });
    }

    private static void _Analyze(OperationAnalysisContext context, IMethodSymbol map)
    {
        // A method group passed as a delegate leaves no record either, wherever it is called.
        var (method, constrainedTo) = context.Operation switch
        {
            IInvocationOperation invocation => (invocation.TargetMethod, invocation.ConstrainedToType),
            IMethodReferenceOperation reference => (reference.Method, reference.ConstrainedToType),
            _ => throw new InvalidOperationException($"Unexpected operation '{context.Operation.Kind}'."),
        };

        if (!string.Equals(method.Name, map.Name, StringComparison.Ordinal) || !method.IsStatic)
        {
            return;
        }

        // The call names either a group or, in generic code, a type parameter that stands for one.
        var group = SymbolEqualityComparer.Default.Equals(method, map)
            ? constrainedTo
            : _GroupThatOwns(context, method, map);

        if (group is not null)
        {
            context.ReportDiagnostic(
                Diagnostic.Create(
                    DiagnosticDescriptors.DirectEndpointGroupMap,
                    context.Operation.Syntax.GetLocation(),
                    group.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
                )
            );
        }
    }

    private static INamedTypeSymbol? _GroupThatOwns(
        OperationAnalysisContext context,
        IMethodSymbol method,
        IMethodSymbol map
    )
    {
        // C# binds a call through a derived group to the base type that declares Map, so read the type the call names.
        var type = _TypeNamedBy(context) ?? method.ContainingType;

        if (!SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(map), method))
        {
            return null;
        }

        // An abstract or generic base is no group itself, so a derived group that calls its Map maps those endpoints once.
        // The same base with other type arguments belongs to another group.
        var isOwnBase =
            (type.IsAbstract || type.IsGenericType)
            && _BasesOf(context.ContainingSymbol.ContainingType).Contains(type, SymbolEqualityComparer.Default);

        return isOwnBase ? null : type;
    }

    private static INamedTypeSymbol? _TypeNamedBy(OperationAnalysisContext context)
    {
        var syntax = context.Operation.Syntax is InvocationExpressionSyntax invocation
            ? invocation.Expression
            : context.Operation.Syntax;

        return syntax is MemberAccessExpressionSyntax access
            ? context.Operation.SemanticModel!.GetSymbolInfo(access.Expression, context.CancellationToken).Symbol
                as INamedTypeSymbol
            : null;
    }

    private static IEnumerable<INamedTypeSymbol> _BasesOf(INamedTypeSymbol? type)
    {
        for (var current = type?.BaseType; current is not null; current = current.BaseType)
        {
            yield return current;
        }
    }
}
