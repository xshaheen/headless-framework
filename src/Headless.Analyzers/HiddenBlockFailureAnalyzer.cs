// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a unit-of-work block that returns a type which hides a failure from the unit: ASP.NET Core's
/// <c>Results&lt;...&gt;</c> or an MVC action result. The unit rolls back a failed <c>IResultOutcome</c>, and these types
/// never are one, so a block that answers with an error would commit what it wrote.
/// </summary>
/// <remarks>
/// A block is any delegate argument that receives an <c>IUnitOfWork</c>, so the rule covers every <c>RunAsync</c>
/// spelling and an application's own wrapper around one. The block of a <c>RunAsync</c> that gives it no unit counts
/// too. It runs in every consumer project, on every edit. A project that references no unit of work, or none of the
/// response types, registers no action.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HiddenBlockFailureAnalyzer : DiagnosticAnalyzer
{
    private static readonly string[] _ResponseNames =
    [
        // The interface that every Results<T1, T2, ...> implements.
        "Microsoft.AspNetCore.Http.INestedHttpResult",
        "Microsoft.AspNetCore.Mvc.IActionResult",
        "Microsoft.AspNetCore.Mvc.Infrastructure.IConvertToActionResult",
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.HiddenBlockFailure];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (UnitOfWorkBlock.Find(start.Compilation) is not { } blocks)
            {
                return;
            }

            var responses = ImmutableArray.CreateBuilder<INamedTypeSymbol>(_ResponseNames.Length);

            foreach (var name in _ResponseNames)
            {
                if (start.Compilation.GetTypeByMetadataName(name) is { } response)
                {
                    responses.Add(response);
                }
            }

            if (responses.Count == 0)
            {
                return;
            }

            var outcome = start.Compilation.GetTypeByMetadataName("Headless.Primitives.IResultOutcome");
            var hiding = responses.ToImmutable();

            start.RegisterOperationAction(
                operation => _AnalyzeArgument(operation, blocks, hiding, outcome),
                OperationKind.Argument
            );
        });
    }

    private static void _AnalyzeArgument(
        OperationAnalysisContext context,
        UnitOfWorkBlock blocks,
        ImmutableArray<INamedTypeSymbol> hiding,
        INamedTypeSymbol? outcome
    )
    {
        var argument = (IArgumentOperation)context.Operation;

        if (
            argument is not { Parameter.Type: INamedTypeSymbol { DelegateInvokeMethod: { } block } parameter }
            || argument.Parent is not IInvocationOperation invocation
            || !(
                _Receives(block, blocks.UnitOfWorkType) || blocks.IsBodyWithoutUnit(invocation.TargetMethod, parameter)
            )
            || block.ReturnType is not INamedTypeSymbol { Arity: 1, Name: "Task" or "ValueTask" } task
            || task.TypeArguments[0] is not INamedTypeSymbol returned
            || !_ImplementsAny(returned, hiding)
            || (outcome is not null && _Implements(returned, outcome))
        )
        {
            return;
        }

        context.ReportDiagnostic(
            Diagnostic.Create(
                DiagnosticDescriptors.HiddenBlockFailure,
                argument.Syntax.GetLocation(),
                invocation.TargetMethod.Name,
                returned.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
            )
        );
    }

    private static bool _Receives(IMethodSymbol block, INamedTypeSymbol unitOfWork)
    {
        foreach (var parameter in block.Parameters)
        {
            if (SymbolEqualityComparer.Default.Equals(parameter.Type, unitOfWork))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _ImplementsAny(INamedTypeSymbol type, ImmutableArray<INamedTypeSymbol> interfaces)
    {
        foreach (var candidate in interfaces)
        {
            if (_Implements(type, candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _Implements(INamedTypeSymbol type, INamedTypeSymbol @interface)
    {
        if (SymbolEqualityComparer.Default.Equals(type, @interface))
        {
            return true;
        }

        foreach (var implemented in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implemented, @interface))
            {
                return true;
            }
        }

        return false;
    }
}
