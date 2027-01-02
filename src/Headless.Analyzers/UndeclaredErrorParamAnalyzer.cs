// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports <c>OrderErrors.Closed().WithParam("closedAt", value)</c> when the catalog entry does not declare
/// <c>closedAt</c>. The value reaches the client, but the OpenAPI document does not list it, so a typed client cannot
/// read it.
/// </summary>
/// <remarks>
/// Only a string literal is a key the rule knows. An error held in a variable is not followed, and a code whose
/// declared params are unknown is skipped.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UndeclaredErrorParamAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.UndeclaredErrorParam];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (
                start.Compilation.GetTypeByMetadataName("Headless.Primitives.ErrorExtensions") is not { } extensions
                || start.Compilation.GetTypeByMetadataName("Headless.Primitives.ResourceCatalogParamsAttribute")
                    is not { } declaredParams
            )
            {
                return;
            }

            start.RegisterOperationAction(
                operation => _AnalyzeCall(operation, extensions, declaredParams),
                OperationKind.Invocation
            );
        });
    }

    private static void _AnalyzeCall(
        OperationAnalysisContext context,
        INamedTypeSymbol extensions,
        INamedTypeSymbol declaredParams
    )
    {
        var call = (IInvocationOperation)context.Operation;

        if (!_AddsParams(call, extensions) || _FindArgument(call, "error") is not { } error)
        {
            return;
        }

        // Two arms can create the same entry, which is still one mistake.
        var codes = _FindCodes(error, extensions).Distinct<IFieldSymbol>(SymbolEqualityComparer.Default).ToArray();

        foreach (var key in _FindLiteralKeys(call))
        {
            foreach (var code in codes)
            {
                if (
                    key.ConstantValue.Value is string name
                    && _FindDeclaredNames(code, declaredParams) is { } names
                    && !names.Contains(name, StringComparer.OrdinalIgnoreCase)
                )
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            DiagnosticDescriptors.UndeclaredErrorParam,
                            key.Syntax.GetLocation(),
                            code.ConstantValue,
                            name
                        )
                    );
                }
            }
        }
    }

    private static bool _AddsParams(IInvocationOperation call, INamedTypeSymbol extensions)
    {
        return call.TargetMethod.Name is "WithParam" or "WithParams"
            && SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, extensions);
    }

    /// <summary>The key of <c>WithParam</c>, or each key of a dictionary written inside <c>WithParams</c>.</summary>
    private static IEnumerable<ILiteralOperation> _FindLiteralKeys(IInvocationOperation call)
    {
        if (_FindArgument(call, "key") is { } key)
        {
            if (_Unwrap(key) is ILiteralOperation literal)
            {
                yield return literal;
            }

            yield break;
        }

        if (
            _FindArgument(call, "values") is not { } values
            || _Unwrap(values) is not IObjectCreationOperation { Initializer: { } initializer }
        )
        {
            yield break;
        }

        foreach (var element in initializer.Initializers)
        {
            var name = element switch
            {
                // ["closedAt"] = value
                ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Arguments.Length: 1 } entry } =>
                    entry.Arguments[0].Value,
                // { "closedAt", value }
                IInvocationOperation { Arguments.Length: 2 } add => add.Arguments[0].Value,
                _ => null,
            };

            if (name is not null && _Unwrap(name) is ILiteralOperation literal)
            {
                yield return literal;
            }
        }
    }

    /// <summary>
    /// Walks from the error to the catalog method that created it, once per arm of a conditional, a <c>??</c>, or a
    /// switch expression.
    /// </summary>
    private static IEnumerable<IFieldSymbol> _FindCodes(IOperation? error, INamedTypeSymbol extensions)
    {
        while (error is not null)
        {
            switch (_Unwrap(error))
            {
                case IWithOperation copy when !_SetsCode(copy):
                    error = copy.Operand;
                    continue;

                case IConditionalAccessOperation access:
                    error = access.WhenNotNull;
                    continue;

                case IConditionalAccessInstanceOperation instance:
                    error = _FindReceiver(instance);
                    continue;

                case IConditionalOperation conditional:
                    foreach (var code in _FindCodes(conditional.WhenTrue, extensions))
                    {
                        yield return code;
                    }

                    error = conditional.WhenFalse;
                    continue;

                case ICoalesceOperation coalesce:
                    foreach (var code in _FindCodes(coalesce.Value, extensions))
                    {
                        yield return code;
                    }

                    error = coalesce.WhenNull;
                    continue;

                case ISwitchExpressionOperation choice:
                    foreach (var code in choice.Arms.SelectMany(arm => _FindCodes(arm.Value, extensions)))
                    {
                        yield return code;
                    }

                    yield break;

                case IInvocationOperation chained
                    when _AddsParams(chained, extensions) && _FindArgument(chained, "error") is { } inner:
                    error = inner;
                    continue;

                case IInvocationOperation created when _FindCode(created.TargetMethod) is { } code:
                    yield return code;
                    yield break;

                default:
                    yield break;
            }
        }
    }

    /// <summary>The value before the <c>?.</c> that <paramref name="instance"/> stands for.</summary>
    private static IOperation? _FindReceiver(IConditionalAccessInstanceOperation instance)
    {
        IOperation child = instance;

        while (child.Parent is { } parent)
        {
            // In a?.B()?.C(), the a of B() sits in the receiver of the inner access, so that access is not its own.
            if (parent is IConditionalAccessOperation access && ReferenceEquals(access.WhenNotNull, child))
            {
                return access.Operation;
            }

            child = parent;
        }

        return null;
    }

    /// <summary>The code of the catalog entry that <paramref name="method"/> creates.</summary>
    private static IFieldSymbol? _FindCode(IMethodSymbol method)
    {
        if (!method.IsStatic || ErrorCatalogCodes.Find(method.ContainingType) is not { } codes)
        {
            return null;
        }

        // A method written by hand over an entry renames the generated one from Closed to _Closed.
        return _FindField(codes, method.Name)
            ?? (
                method.Name.StartsWith("_", StringComparison.Ordinal)
                    ? _FindField(codes, method.Name.Substring(1))
                    : null
            );
    }

    private static IFieldSymbol? _FindField(INamedTypeSymbol codes, string name)
    {
        return codes.GetMembers(name).OfType<IFieldSymbol>().FirstOrDefault();
    }

    /// <summary>The names the entry declares, or <see langword="null"/> when nothing states them.</summary>
    private static IEnumerable<string>? _FindDeclaredNames(IFieldSymbol code, INamedTypeSymbol declaredParams)
    {
        foreach (var attribute in code.GetAttributes())
        {
            if (
                SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, declaredParams)
                && attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0] is { Kind: TypedConstantKind.Array, IsNull: false } names
            )
            {
                return names.Values.Select(static name => name.Value).OfType<string>();
            }
        }

        return null;
    }

    private static bool _SetsCode(IWithOperation copy)
    {
        return copy.Initializer.Initializers.Any(static initializer =>
            initializer is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.Name: "Code" } }
        );
    }

    private static IOperation? _FindArgument(IInvocationOperation call, string parameter)
    {
        foreach (var argument in call.Arguments)
        {
            if (string.Equals(argument.Parameter?.Name, parameter, StringComparison.Ordinal))
            {
                return argument.Value;
            }
        }

        return null;
    }

    private static IOperation _Unwrap(IOperation value)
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

                default:
                    return value;
            }
        }
    }
}
