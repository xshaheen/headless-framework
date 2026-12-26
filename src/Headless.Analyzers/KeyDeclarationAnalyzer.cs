// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a typed key that is not declared in a <c>static readonly</c> field with a constant name, and a
/// <c>CacheEntry</c> or <c>LockKey</c> whose constructor always throws.
/// </summary>
/// <remarks>
/// It runs in every consumer project, on every edit. A project that references none of the key types registers no action,
/// and a creation that is not reported allocates nothing. One creation gets one report: a constructor that always throws
/// comes first, because moving the declaration into a field would not make it work.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class KeyDeclarationAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.InvalidKeyDeclaration, DiagnosticDescriptors.UndeclaredKey];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (KeyDeclarationTypes.Find(start.Compilation) is { } keys)
            {
                start.RegisterOperationAction(operation => _Analyze(operation, keys), OperationKind.ObjectCreation);
            }
        });
    }

    private static void _Analyze(OperationAnalysisContext context, KeyDeclarationTypes keys)
    {
        var creation = (IObjectCreationOperation)context.Operation;

        if (creation.Type is not INamedTypeSymbol type)
        {
            return;
        }

        var isDefinition = keys.IsDefinition(type);
        var isKeyless = !isDefinition && keys.IsKeyless(type);

        if (!isDefinition && !isKeyless && !keys.IsKeyed(type))
        {
            return;
        }

        // The package that declares the key is where its FromRuntimeName factory calls the constructor.
        if (SymbolEqualityComparer.Default.Equals(context.ContainingSymbol.ContainingAssembly, type.ContainingAssembly))
        {
            return;
        }

        var refusal =
            isDefinition ? null
            : isKeyless ? _FindRefusedName(creation)
            : _FindRefusedKeyType(creation, type, keys);

        if (refusal is not null)
        {
            _Report(context, DiagnosticDescriptors.InvalidKeyDeclaration, creation, type, refusal);

            return;
        }

        var problem =
            !_IsStaticReadonlyField(creation) ? "outside a 'static readonly' field"
            : !_HasConstantName(creation) ? "with a name that is not a constant"
            : null;

        if (problem is not null)
        {
            var otherwise = isDefinition
                ? $"call '{type.Name}.FromRuntimeName' when the name exists only at run time"
                : $"pass the part that varies as the key of a '{_GetKeyedName(type)}'";

            _Report(context, DiagnosticDescriptors.UndeclaredKey, creation, type, problem, otherwise);
        }
    }

    private static void _Report(
        OperationAnalysisContext context,
        DiagnosticDescriptor rule,
        IObjectCreationOperation creation,
        INamedTypeSymbol type,
        params object[] details
    )
    {
        context.ReportDiagnostic(
            Diagnostic.Create(
                rule,
                creation.Syntax.GetLocation(),
                [type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), .. details]
            )
        );
    }

    /// <summary>Says why a key that takes no value refuses its name, when the name is known.</summary>
    private static string? _FindRefusedName(IObjectCreationOperation creation)
    {
        if (
            creation.Arguments.IsEmpty
            || creation.Arguments[0].Value.ConstantValue is not { HasValue: true, Value: string name }
            || name.IndexOf(':') < 0
        )
        {
            return null;
        }

        return $"it takes no key, so its name cannot contain ':'; name it '{name.Replace(':', '.')}', or declare a key type";
    }

    /// <summary>Says why a key type cannot be used without a function that formats it.</summary>
    private static string? _FindRefusedKeyType(
        IObjectCreationOperation creation,
        INamedTypeSymbol type,
        KeyDeclarationTypes keys
    )
    {
        var keyType = type.TypeArguments[0];

        if (creation.Constructor is not { Parameters.Length: 1 } || keys.HasTextForm(keyType))
        {
            return null;
        }

        return $"'{keyType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' has no text form of its own; "
            + "pass a function that formats it as the second argument";
    }

    private static string _GetKeyedName(INamedTypeSymbol type)
    {
        return string.Equals(type.Name, "CacheEntry", StringComparison.Ordinal)
            ? "CacheEntry<TKey, TValue>"
            : "LockKey<TKey>";
    }

    private static bool _IsStaticReadonlyField(IObjectCreationOperation creation)
    {
        var parent = creation.Parent;

        while (parent is IConversionOperation)
        {
            parent = parent.Parent;
        }

        return parent switch
        {
            IFieldInitializerOperation { InitializedFields: { Length: > 0 } fields } => _IsStaticReadonly(fields[0]),
            // The compiler allows this only in the static constructor, which runs once.
            ISimpleAssignmentOperation { Target: IFieldReferenceOperation target } => _IsStaticReadonly(target.Field),
            _ => false,
        };
    }

    private static bool _IsStaticReadonly(IFieldSymbol field)
    {
        return field is { IsStatic: true, IsReadOnly: true };
    }

    private static bool _HasConstantName(IObjectCreationOperation creation)
    {
        foreach (var argument in creation.Arguments)
        {
            if (argument.Parameter?.Ordinal == 0)
            {
                // Code that does not compile yet has its own error.
                return argument.Value.ConstantValue.HasValue || argument.Value is IInvalidOperation;
            }
        }

        return true;
    }
}
