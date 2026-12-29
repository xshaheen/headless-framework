// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Resources.Generator.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Resources.Generator.Diagnostics;

/// <summary>
/// Companion Roslyn analyzer shipped with <c>Headless.Resources.Generator</c>:
/// <list type="bullet">
/// <item><c>HRESX100</c>: flags raw string literals passed as the code of any <c>Error</c>: to the constructor of a
/// kind, to the factories of <c>Error</c> such as <c>Error.Conflict</c>, to the base constructor of a custom error, or in
/// an initializer such as <c>error with { Code = "..." }</c>.</item>
/// <item><c>HRESX010</c>: flags duplicate wire codes shared between generated catalogs and hand-written
/// <c>*ErrorCodes</c> classes in the same compilation.</item>
/// </list>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ErrorCodeLiteralAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.RawErrorCodeLiteral, DiagnosticDescriptors.DuplicateWireCode];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static startContext =>
        {
            var compilation = startContext.Compilation;
            if (compilation.GetTypeByMetadataName("Headless.Primitives.Error") is { } errorType)
            {
                startContext.RegisterOperationAction(
                    opContext => _AnalyzeObjectCreation(opContext, errorType),
                    OperationKind.ObjectCreation
                );

                startContext.RegisterOperationAction(
                    opContext => _AnalyzeInvocation(opContext, errorType),
                    OperationKind.Invocation
                );

                startContext.RegisterOperationAction(
                    opContext => _AnalyzeAssignment(opContext, errorType),
                    OperationKind.SimpleAssignment
                );
            }

            startContext.RegisterCompilationEndAction(_CheckDuplicateErrorCodes);
        });
    }

    private static void _AnalyzeObjectCreation(OperationAnalysisContext context, INamedTypeSymbol errorType)
    {
        var creation = (IObjectCreationOperation)context.Operation;

        if (_IsError(creation.Constructor?.ContainingType, errorType))
        {
            _CheckCodeArgument(context, creation.Arguments);
        }
    }

    private static void _AnalyzeInvocation(OperationAnalysisContext context, INamedTypeSymbol errorType)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;

        // A factory of Error, or the constructor a derived error passes its code to. Only a member that takes a code has a
        // parameter named "code", so no list of names is needed. An instance method with one, such as Find, looks a code up
        // instead of defining it.
        if (
            method.MethodKind == MethodKind.Constructor
                ? _IsError(method.ContainingType, errorType)
                : method.IsStatic && SymbolEqualityComparer.Default.Equals(method.ContainingType, errorType)
        )
        {
            _CheckCodeArgument(context, invocation.Arguments);
        }
    }

    private static void _AnalyzeAssignment(OperationAnalysisContext context, INamedTypeSymbol errorType)
    {
        var assignment = (ISimpleAssignmentOperation)context.Operation;

        if (
            assignment.Target is IPropertyReferenceOperation { Property: { Name: "Code" } property }
            && SymbolEqualityComparer.Default.Equals(property.ContainingType, errorType)
        )
        {
            _CheckCode(context, assignment.Value);
        }
    }

    private static bool _IsError(INamedTypeSymbol? type, INamedTypeSymbol errorType)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, errorType))
            {
                return true;
            }
        }

        return false;
    }

    private static void _CheckCodeArgument(
        OperationAnalysisContext context,
        ImmutableArray<IArgumentOperation> arguments
    )
    {
        foreach (var argument in arguments)
        {
            if (argument.ArgumentKind == ArgumentKind.DefaultValue)
            {
                continue;
            }

            if (!string.Equals(argument.Parameter?.Name, "code", StringComparison.Ordinal))
            {
                continue;
            }

            _CheckCode(context, argument.Value);
        }
    }

    private static void _CheckCode(OperationAnalysisContext context, IOperation value)
    {
        if (value.Type?.SpecialType == SpecialType.System_String && _IsRawStringLiteral(value, out var literalText))
        {
            context.ReportDiagnostic(
                Diagnostic.Create(DiagnosticDescriptors.RawErrorCodeLiteral, value.Syntax.GetLocation(), literalText)
            );
        }
    }

    private static bool _IsRawStringLiteral(IOperation value, out string literalText)
    {
        // Unwrap implicit conversions and parentheses.
        while (value is IConversionOperation { IsImplicit: true } or IParenthesizedOperation)
        {
            value = value is IConversionOperation conversion
                ? conversion.Operand
                : ((IParenthesizedOperation)value).Operand;
        }

        if (value is ILiteralOperation { ConstantValue: { HasValue: true, Value: string text } })
        {
            literalText = text;
            return true;
        }

        // A type or member name is no more a declared code than a literal is.
        if (value is INameOfOperation || value.Syntax is InterpolatedStringExpressionSyntax)
        {
            literalText = value.Syntax.ToString();
            return true;
        }

        if (value is IInterpolatedStringAdditionOperation interpolatedAdd)
        {
            if (_IsRawStringLiteral(interpolatedAdd.Left, out _) || _IsRawStringLiteral(interpolatedAdd.Right, out _))
            {
                literalText = interpolatedAdd.Syntax.ToString();
                return true;
            }
        }

        if (value is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } binary)
        {
            if (_IsRawStringLiteral(binary.LeftOperand, out _) || _IsRawStringLiteral(binary.RightOperand, out _))
            {
                literalText = binary.ConstantValue is { HasValue: true, Value: string folded }
                    ? folded
                    : binary.Syntax.ToString();
                return true;
            }
        }

        if (value is IConditionalOperation conditional)
        {
            return _IsRawStringLiteral(conditional.WhenTrue, out literalText)
                || (conditional.WhenFalse is not null && _IsRawStringLiteral(conditional.WhenFalse, out literalText));
        }

        if (value is ICoalesceOperation coalesce)
        {
            return _IsRawStringLiteral(coalesce.Value, out literalText)
                || _IsRawStringLiteral(coalesce.WhenNull, out literalText);
        }

        if (value is ISwitchExpressionOperation switchExpr)
        {
            foreach (var arm in switchExpr.Arms)
            {
                if (_IsRawStringLiteral(arm.Value, out literalText))
                {
                    return true;
                }
            }
        }

        literalText = string.Empty;
        return false;
    }

    private static void _CheckDuplicateErrorCodes(CompilationAnalysisContext context)
    {
        var codeOwners = new Dictionary<string, (string QualifiedName, Location? Location, bool IsGenerated)>(
            StringComparer.Ordinal
        );
        var sqlErrorCodesType = context.Compilation.GetTypeByMetadataName("Headless.SqlErrorCodes");
        _CollectErrorCodeTypes(context.Compilation.Assembly.GlobalNamespace, sqlErrorCodesType, codeOwners, context);
    }

    private static void _CollectErrorCodeTypes(
        INamespaceSymbol ns,
        INamedTypeSymbol? sqlErrorCodesType,
        Dictionary<string, (string QualifiedName, Location? Location, bool IsGenerated)> codeOwners,
        CompilationAnalysisContext context
    )
    {
        foreach (var type in ns.GetTypeMembers())
        {
            var isGeneratedCodesParent =
                type.IsStatic
                && (
                    type.Name.EndsWith("Errors", StringComparison.Ordinal)
                    || type.Name.EndsWith("Messages", StringComparison.Ordinal)
                )
                && type.GetAttributes()
                    .Any(a =>
                        string.Equals(a.AttributeClass?.Name, "GeneratedCodeAttribute", StringComparison.Ordinal)
                    );

            if (isGeneratedCodesParent)
            {
                var codesNested = type.GetTypeMembers("Codes").FirstOrDefault();
                if (codesNested is not null)
                {
                    _CollectConstantsRecursive(codesNested, isGenerated: true, codeOwners, context);
                }

                continue;
            }

            if (
                type.IsStatic
                && type.Name.EndsWith("ErrorCodes", StringComparison.Ordinal)
                && !SymbolEqualityComparer.Default.Equals(type, sqlErrorCodesType)
            )
            {
                _CollectConstantsRecursive(type, isGenerated: false, codeOwners, context);
            }
        }

        foreach (var childNs in ns.GetNamespaceMembers())
        {
            _CollectErrorCodeTypes(childNs, sqlErrorCodesType, codeOwners, context);
        }
    }

    private static void _CollectConstantsRecursive(
        INamedTypeSymbol type,
        bool isGenerated,
        Dictionary<string, (string QualifiedName, Location? Location, bool IsGenerated)> codeOwners,
        CompilationAnalysisContext context
    )
    {
        foreach (var member in type.GetMembers())
        {
            if (
                member is IFieldSymbol
                {
                    IsConst: true,
                    Type.SpecialType: SpecialType.System_String,
                    ConstantValue: string code
                } field
            )
            {
                var qualifiedName = $"{type.ToDisplayString()}.{field.Name}";
                var location = field.Locations.FirstOrDefault(l => l.IsInSource);

                if (codeOwners.TryGetValue(code, out var existing))
                {
                    // Generator already reports duplicate codes between two generated catalogs; only report when at
                    // least one side is a hand-written *ErrorCodes class.
                    if (!existing.IsGenerated || !isGenerated)
                    {
                        var reportLocation = !isGenerated ? location : existing.Location;
                        context.ReportDiagnostic(
                            Diagnostic.Create(
                                DiagnosticDescriptors.DuplicateWireCode,
                                reportLocation ?? Location.None,
                                code,
                                existing.QualifiedName,
                                qualifiedName
                            )
                        );
                    }
                }
                else
                {
                    codeOwners.Add(code, (qualifiedName, location, isGenerated));
                }
            }
            else if (
                member is INamedTypeSymbol nested
                && nested.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
            )
            {
                _CollectConstantsRecursive(nested, isGenerated, codeOwners, context);
            }
        }
    }
}
