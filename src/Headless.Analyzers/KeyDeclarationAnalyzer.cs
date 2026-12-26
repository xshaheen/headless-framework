// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a typed key that is not declared in a <c>static readonly</c> field with a constant name.
/// </summary>
/// <remarks>
/// It runs in every consumer project, on every edit. A project that references none of the key types registers no action,
/// and a creation that is not reported allocates nothing.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class KeyDeclarationAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// The key types. Each one takes its name as the first constructor argument, and has a <c>FromRuntimeName</c>
    /// factory on the type of the same name without type parameters.
    /// </summary>
    private static readonly string[] _KeyNames =
    [
        "Headless.Permissions.Permission",
        "Headless.Settings.Setting`1",
        "Headless.Features.Feature`1",
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.UndeclaredKey];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            var keys = _Resolve(start.Compilation);

            if (!keys.IsEmpty)
            {
                start.RegisterOperationAction(operation => _Analyze(operation, keys), OperationKind.ObjectCreation);
            }
        });
    }

    private static void _Analyze(OperationAnalysisContext context, ImmutableArray<INamedTypeSymbol> keys)
    {
        var creation = (IObjectCreationOperation)context.Operation;

        if (creation.Type is not INamedTypeSymbol type || !_IsKey(type, keys))
        {
            return;
        }

        // The package that declares the key is where its FromRuntimeName factory calls the constructor.
        if (SymbolEqualityComparer.Default.Equals(context.ContainingSymbol.ContainingAssembly, type.ContainingAssembly))
        {
            return;
        }

        var problem =
            !_IsStaticReadonlyField(creation) ? "outside a 'static readonly' field"
            : !_HasConstantName(creation) ? "with a name that is not a constant"
            : null;

        if (problem is not null)
        {
            context.ReportDiagnostic(
                Diagnostic.Create(
                    DiagnosticDescriptors.UndeclaredKey,
                    creation.Syntax.GetLocation(),
                    type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    problem,
                    type.Name
                )
            );
        }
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

    private static bool _IsKey(INamedTypeSymbol type, ImmutableArray<INamedTypeSymbol> keys)
    {
        foreach (var key in keys)
        {
            if (SymbolEqualityComparer.Default.Equals(key, type.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
    }

    private static ImmutableArray<INamedTypeSymbol> _Resolve(Compilation compilation)
    {
        var builder = ImmutableArray.CreateBuilder<INamedTypeSymbol>(_KeyNames.Length);

        foreach (var name in _KeyNames)
        {
            if (compilation.GetTypeByMetadataName(name) is { } type)
            {
                builder.Add(type);
            }
        }

        return builder.ToImmutable();
    }
}
