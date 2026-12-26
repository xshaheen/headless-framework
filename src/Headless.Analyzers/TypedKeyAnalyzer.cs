// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a literal or constant string given to a cache as a key or to a lock as a resource.
/// </summary>
/// <remarks>
/// It runs in every consumer project, on every edit. A project that references neither the cache nor the locks registers
/// no action, and a call that is not reported allocates nothing. A computed string is never reported, because a package
/// that serves the string members has only that.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TypedKeyAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.LiteralKey];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (KeyTypes.Find(start.Compilation) is not { } types)
            {
                return;
            }

            start.RegisterOperationAction(operation => _AnalyzeCall(operation, types), OperationKind.Invocation);
            start.RegisterOperationAction(
                operation => _AnalyzeCreation(operation, types),
                OperationKind.ObjectCreation
            );
        });
    }

    private static void _AnalyzeCall(OperationAnalysisContext context, KeyTypes types)
    {
        var invocation = (IInvocationOperation)context.Operation;

        _AnalyzeArguments(context, types, invocation.TargetMethod, invocation.Arguments);
    }

    private static void _AnalyzeCreation(OperationAnalysisContext context, KeyTypes types)
    {
        var creation = (IObjectCreationOperation)context.Operation;

        if (creation.Constructor is { } constructor)
        {
            _AnalyzeArguments(context, types, constructor, creation.Arguments);
        }
    }

    private static void _AnalyzeArguments(
        OperationAnalysisContext context,
        KeyTypes types,
        IMethodSymbol method,
        ImmutableArray<IArgumentOperation> arguments
    )
    {
        // A helper inside a class that implements a cache or a lock is not a call to one, whatever it names its parameters.
        if (method.DeclaredAccessibility != Accessibility.Public)
        {
            return;
        }

        foreach (var argument in arguments)
        {
            // The name is the cheapest check, and it decides almost every call.
            if (
                argument.ArgumentKind != ArgumentKind.Explicit
                || argument.Parameter is not { } parameter
                || KeyTypes.GetFamily(parameter) is not { } family
                || !types.TakesKeys(method.ContainingType, family)
            )
            {
                continue;
            }

            _AnalyzeKeys(context, method, family, argument.Value);
        }
    }

    /// <summary>Checks a key, each key of a collection written at the call, and each branch that can give one.</summary>
    private static void _AnalyzeKeys(
        OperationAnalysisContext context,
        IMethodSymbol method,
        KeyFamily family,
        IOperation? value
    )
    {
        while (value is IConversionOperation { ConstantValue.HasValue: false } conversion)
        {
            value = conversion.Operand;
        }

        switch (value)
        {
            case null:
                break;
            case { ConstantValue.HasValue: true }:
                _AnalyzeKey(context, method, family, value);
                break;
            case IArrayCreationOperation { Initializer: { } initializer }:
                foreach (var element in initializer.ElementValues)
                {
                    _AnalyzeKeys(context, method, family, element);
                }

                break;
            case ICollectionExpressionOperation collection:
                foreach (var element in collection.Elements)
                {
                    _AnalyzeKeys(context, method, family, element);
                }

                break;
            case IObjectCreationOperation { Initializer: { } initializer }:
                foreach (var element in initializer.Initializers)
                {
                    // { "key" } and { "key", value } call Add, and { ["key"] = value } sets the indexer.
                    var key = element switch
                    {
                        IInvocationOperation { Arguments: { Length: > 0 } added } => added[0].Value,
                        ISimpleAssignmentOperation
                        {
                            Target: IPropertyReferenceOperation { Arguments: { Length: 1 } index }
                        } => index[0].Value,
                        _ => null,
                    };

                    _AnalyzeKeys(context, method, family, key);
                }

                break;
            case IConditionalOperation conditional:
                _AnalyzeKeys(context, method, family, conditional.WhenTrue);
                _AnalyzeKeys(context, method, family, conditional.WhenFalse);
                break;
            case ISwitchExpressionOperation choice:
                foreach (var arm in choice.Arms)
                {
                    _AnalyzeKeys(context, method, family, arm.Value);
                }

                break;
            case ICoalesceOperation coalesce:
                _AnalyzeKeys(context, method, family, coalesce.Value);
                _AnalyzeKeys(context, method, family, coalesce.WhenNull);
                break;
        }
    }

    private static void _AnalyzeKey(
        OperationAnalysisContext context,
        IMethodSymbol method,
        KeyFamily family,
        IOperation value
    )
    {
        if (value.ConstantValue is not { HasValue: true, Value: string literal })
        {
            return;
        }

        // The suggested name must be one the declaration accepts, and a key that takes no value cannot contain ':'.
        var name = literal.Replace(':', '.');
        var isCache = family == KeyFamily.Cache;

        context.ReportDiagnostic(
            Diagnostic.Create(
                DiagnosticDescriptors.LiteralKey,
                value.Syntax.GetLocation(),
                method.MethodKind == MethodKind.Constructor ? method.ContainingType.Name : method.Name,
                isCache ? "cache key" : "lock resource",
                literal,
                isCache ? $"CacheEntry<{_GetValueType(method)}>" : "LockKey",
                name
            )
        );
    }

    private static string _GetValueType(IMethodSymbol method)
    {
        var type =
            method.TypeArguments.Length == 1 ? method.TypeArguments[0]
            : method.ContainingType.TypeArguments.Length == 1 ? method.ContainingType.TypeArguments[0]
            : null;

        return type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "TValue";
    }
}
