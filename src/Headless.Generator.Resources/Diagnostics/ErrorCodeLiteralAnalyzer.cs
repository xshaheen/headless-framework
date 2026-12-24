// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Generator.Resources.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Generator.Resources.Diagnostics;

/// <summary>
/// Companion Roslyn analyzer shipped with <c>Headless.Generator.Resources</c>:
/// <list type="bullet">
/// <item><c>HRESX100</c>: flags raw string literals passed as error codes to <c>ErrorDescriptor</c>,
/// <c>ConflictError</c>, <c>ApiResult.Conflict/Forbidden/Unauthorized</c>, and <c>ApiResultError.Custom</c>.</item>
/// <item><c>HRESX010</c>: flags duplicate wire codes shared between generated catalogs and hand-written
/// <c>*ErrorCodes</c> classes in the same compilation.</item>
/// </list>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ErrorCodeLiteralAnalyzer : DiagnosticAnalyzer
{
    private static readonly HashSet<string> _ApiResultCodeMethods =
    [
        with(StringComparer.Ordinal),
        "Conflict",
        "Forbidden",
        "Unauthorized",
        "PreconditionFailed",
        "TooManyRequests",
        "ServiceUnavailable",
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.RawErrorCodeLiteral, DiagnosticDescriptors.DuplicateWireCode];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static startContext =>
        {
            var compilation = startContext.Compilation;
            var errorDescriptorType = compilation.GetTypeByMetadataName("Headless.Primitives.ErrorDescriptor");
            var conflictErrorType = compilation.GetTypeByMetadataName("Headless.Primitives.ConflictError");
            var apiResultType = compilation.GetTypeByMetadataName("Headless.Primitives.ApiResult");
            var apiResultGenericType = compilation.GetTypeByMetadataName("Headless.Primitives.ApiResult`1");
            var apiResultErrorType = compilation.GetTypeByMetadataName("Headless.Primitives.ApiResultError");

            if (
                errorDescriptorType is not null
                || conflictErrorType is not null
                || apiResultType is not null
                || apiResultGenericType is not null
                || apiResultErrorType is not null
            )
            {
                startContext.RegisterOperationAction(
                    opContext => _AnalyzeObjectCreation(opContext, errorDescriptorType, conflictErrorType),
                    OperationKind.ObjectCreation
                );

                startContext.RegisterOperationAction(
                    opContext => _AnalyzeInvocation(opContext, apiResultType, apiResultGenericType, apiResultErrorType),
                    OperationKind.Invocation
                );
            }

            startContext.RegisterCompilationEndAction(_CheckDuplicateErrorCodes);
        });
    }

    private static void _AnalyzeObjectCreation(
        OperationAnalysisContext context,
        INamedTypeSymbol? errorDescriptorType,
        INamedTypeSymbol? conflictErrorType
    )
    {
        var creation = (IObjectCreationOperation)context.Operation;
        var targetType = creation.Constructor?.ContainingType;
        if (targetType is null)
        {
            return;
        }

        if (
            !SymbolEqualityComparer.Default.Equals(targetType, errorDescriptorType)
            && !SymbolEqualityComparer.Default.Equals(targetType, conflictErrorType)
        )
        {
            return;
        }

        _CheckCodeArgument(context, creation.Arguments);
    }

    private static void _AnalyzeInvocation(
        OperationAnalysisContext context,
        INamedTypeSymbol? apiResultType,
        INamedTypeSymbol? apiResultGenericType,
        INamedTypeSymbol? apiResultErrorType
    )
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        var containingType = method.ContainingType;
        if (containingType is null)
        {
            return;
        }

        var isApiResultMethod =
            (
                SymbolEqualityComparer.Default.Equals(containingType, apiResultType)
                || SymbolEqualityComparer.Default.Equals(containingType.OriginalDefinition, apiResultGenericType)
            ) && _ApiResultCodeMethods.Contains(method.Name);

        var isCustomErrorMethod =
            SymbolEqualityComparer.Default.Equals(containingType, apiResultErrorType)
            && string.Equals(method.Name, "Custom", StringComparison.Ordinal);

        if (!isApiResultMethod && !isCustomErrorMethod)
        {
            return;
        }

        _CheckCodeArgument(context, invocation.Arguments);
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

            if (argument.Value.Type?.SpecialType != SpecialType.System_String)
            {
                continue;
            }

            if (_IsRawStringLiteral(argument.Value, out var literalText))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        DiagnosticDescriptors.RawErrorCodeLiteral,
                        argument.Value.Syntax.GetLocation(),
                        literalText
                    )
                );
            }
        }
    }

    private static bool _IsRawStringLiteral(IOperation value, out string literalText)
    {
        // Unwrap implicit conversions.
        while (value is IConversionOperation conversion && conversion.IsImplicit)
        {
            value = conversion.Operand;
        }

        if (value is ILiteralOperation { ConstantValue: { HasValue: true, Value: string text } })
        {
            literalText = text;
            return true;
        }

        if (value.Syntax is InterpolatedStringExpressionSyntax interpolated)
        {
            literalText = interpolated.ToString();
            return true;
        }

        literalText = string.Empty;
        return false;
    }

    private static void _CheckDuplicateErrorCodes(CompilationAnalysisContext context)
    {
        var codeOwners = new Dictionary<string, (string QualifiedName, Location? Location, bool IsGenerated)>(
            StringComparer.Ordinal
        );
        _CollectErrorCodeTypes(context.Compilation.Assembly.GlobalNamespace, codeOwners, context);
    }

    private static void _CollectErrorCodeTypes(
        INamespaceSymbol ns,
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

            if (type.IsStatic && type.Name.EndsWith("ErrorCodes", StringComparison.Ordinal))
            {
                _CollectConstantsRecursive(type, isGenerated: false, codeOwners, context);
            }
        }

        foreach (var childNs in ns.GetNamespaceMembers())
        {
            _CollectErrorCodeTypes(childNs, codeOwners, context);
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
            else if (member is INamedTypeSymbol nested && nested.DeclaredAccessibility == Accessibility.Public)
            {
                _CollectConstantsRecursive(nested, isGenerated, codeOwners, context);
            }
        }
    }
}
