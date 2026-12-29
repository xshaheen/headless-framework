// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports one broken rule, such as <c>OrderErrors.QuantityTooSmall(1)</c>, that is returned, thrown, or converted to a
/// response as if it were the whole answer. Nothing in it names the field, so the client gets it under an empty name.
/// </summary>
/// <remarks>
/// A rule and the set that <c>Error.Validation(...)</c> builds share a type, so only an expression that creates a rule
/// counts: an entry of an error catalog, or the constructor. A rule held in a variable is not followed.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LoneValidationRuleAnalyzer : DiagnosticAnalyzer
{
    private const string _CatalogGenerator = "Headless.Generator.Resources";

    // What a Result, a Result<T>, or a throw takes an error through.
    private static readonly string[] _AnswerNames =
    [
        "Headless.Primitives.Result",
        "Headless.Primitives.Result`1",
        "System.Exception",
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.LoneValidationRule];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (
                start.Compilation.GetTypeByMetadataName("Headless.Primitives.ValidationError") is not { } rule
                || start.Compilation.GetTypeByMetadataName("Headless.Primitives.Error") is not { } error
            )
            {
                return;
            }

            var answers = TypeLookup.Resolve(start.Compilation, _AnswerNames);

            start.RegisterOperationAction(
                operation => _AnalyzeConversion(operation, rule, answers),
                OperationKind.Conversion
            );
            start.RegisterOperationAction(operation => _AnalyzeCall(operation, rule, error), OperationKind.Invocation);
        });
    }

    private static void _AnalyzeConversion(
        OperationAnalysisContext context,
        INamedTypeSymbol rule,
        ImmutableArray<INamedTypeSymbol> answers
    )
    {
        var conversion = (IConversionOperation)context.Operation;

        if (conversion.Type is INamedTypeSymbol target && TypeLookup.Contains(answers, target))
        {
            _Report(context, conversion.Operand, rule);
        }
    }

    private static void _AnalyzeCall(OperationAnalysisContext context, INamedTypeSymbol rule, INamedTypeSymbol error)
    {
        var call = (IInvocationOperation)context.Operation;

        switch (call.TargetMethod.Name)
        {
            case "ToException" when call.Instance is { } thrown:
                _Report(context, thrown, rule);
                break;

            case "Failure"
            or "ToHttpResult"
            or "ToActionResult":
                foreach (var argument in call.Arguments)
                {
                    if (SymbolEqualityComparer.Default.Equals(argument.Parameter?.Type, error))
                    {
                        _Report(context, argument.Value, rule);
                    }
                }

                break;
        }
    }

    /// <summary>
    /// Walks from the answer to what created it, once per arm of a conditional, a <c>??</c>, or a switch expression.
    /// </summary>
    private static void _Report(OperationAnalysisContext context, IOperation value, INamedTypeSymbol rule)
    {
        while (true)
        {
            switch (value)
            {
                case IParenthesizedOperation parenthesized:
                    value = parenthesized.Operand;
                    continue;

                case IConversionOperation conversion:
                    value = conversion.Operand;
                    continue;

                case IWithOperation copy:
                    value = copy.Operand;
                    continue;

                case IConditionalOperation { WhenFalse: { } whenFalse } conditional:
                    _Report(context, conditional.WhenTrue, rule);
                    value = whenFalse;
                    continue;

                case ICoalesceOperation coalesce:
                    _Report(context, coalesce.Value, rule);
                    value = coalesce.WhenNull;
                    continue;

                case ISwitchExpressionOperation choice:
                    foreach (var arm in choice.Arms)
                    {
                        _Report(context, arm.Value, rule);
                    }

                    return;

                // OrderErrors.QuantityTooSmall(1).WithParam("unit", "box") is still that rule.
                case IInvocationOperation
                {
                    TargetMethod: { IsExtensionMethod: true, Name: "WithParam" or "WithParams" },
                    Arguments.Length: > 0,
                } chained:
                    value = chained.Arguments[0].Value;
                    continue;

                case IInvocationOperation call when _IsCatalogRule(call.TargetMethod, rule):
                    _Report(context, call, $"{call.TargetMethod.ContainingType.Name}.{call.TargetMethod.Name}(...)");
                    return;

                case IObjectCreationOperation { Constructor.Parameters: { Length: > 0 } parameters }
                    when parameters[0].Type.SpecialType is SpecialType.System_String
                        && SymbolEqualityComparer.Default.Equals(value.Type, rule):
                    _Report(context, value, "new ValidationError(...)");
                    return;

                default:
                    return;
            }
        }
    }

    private static void _Report(OperationAnalysisContext context, IOperation operation, string name)
    {
        context.ReportDiagnostic(
            Diagnostic.Create(DiagnosticDescriptors.LoneValidationRule, operation.Syntax.GetLocation(), name)
        );
    }

    /// <summary>Whether <paramref name="method"/> is an entry of an error catalog.</summary>
    private static bool _IsCatalogRule(IMethodSymbol method, INamedTypeSymbol rule)
    {
        return method.IsStatic
            && SymbolEqualityComparer.Default.Equals(method.ReturnType, rule)
            && _FindCodes(method.ContainingType) is { } codes
            && !codes.GetMembers(method.Name).IsEmpty;
    }

    /// <summary>
    /// The class that declares the codes of <paramref name="section"/>: <c>Catalog.Codes</c>, or
    /// <c>Catalog.Codes.Section</c>. Every entry has a code there under its own name. A method added by hand to the
    /// partial class has none, and it can return a set that names its fields.
    /// </summary>
    private static INamedTypeSymbol? _FindCodes(INamedTypeSymbol? section)
    {
        if (section is null)
        {
            return null;
        }

        // The generator marks the outermost class of a catalog.
        foreach (var attribute in section.GetAttributes())
        {
            if (
                attribute is { AttributeClass.Name: "GeneratedCodeAttribute", ConstructorArguments.Length: > 0 }
                && attribute.ConstructorArguments[0].Value is _CatalogGenerator
            )
            {
                return _FindNested(section, "Codes");
            }
        }

        return _FindCodes(section.ContainingType) is { } parent ? _FindNested(parent, section.Name) : null;
    }

    private static INamedTypeSymbol? _FindNested(INamedTypeSymbol type, string name)
    {
        var nested = type.GetTypeMembers(name);

        return nested.IsEmpty ? null : nested[0];
    }
}
