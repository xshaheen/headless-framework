// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Analyzers;

/// <summary>
/// Reports a typed key that is not declared in a <c>static readonly</c> field with a constant name, and one whose
/// constructor always throws.
/// </summary>
/// <remarks>
/// It runs in every consumer project, on every edit. A project that references none of the key types registers no action,
/// and a creation that is not reported allocates nothing. One creation gets one report: a constructor that always throws
/// comes first, because moving the declaration into a field would not make it work.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class KeyDeclarationAnalyzer : DiagnosticAnalyzer
{
    private const int _MessageNameMaxLength = 200;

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

        var isTopic = keys.IsTopic(type);
        var isDefinition = !isTopic && keys.IsDefinition(type);
        var isKeyless = !isTopic && !isDefinition && keys.IsKeyless(type);

        if (!isTopic && !isDefinition && !isKeyless && !keys.IsKeyed(type))
        {
            return;
        }

        // The package that declares the key is where its FromRuntimeName factory calls the constructor.
        if (SymbolEqualityComparer.Default.Equals(context.ContainingSymbol.ContainingAssembly, type.ContainingAssembly))
        {
            return;
        }

        var refusal = _FindBlankName(creation)
            ?? (
                isTopic ? _FindRefusedMessageName(creation)
                : isDefinition ? _FindRefusedScope(creation)
                : isKeyless ? _FindRefusedSeparator(creation)
                : _FindRefusedFormatter(creation, type, keys)
            );

        if (refusal is not null)
        {
            _Report(context, DiagnosticDescriptors.InvalidKeyDeclaration, creation, type, refusal);

            return;
        }

        var problem =
            !_IsStaticReadonlyField(creation) ? "outside a 'static readonly' field"
            // The generated module reads the value of the field, and the build does not run a constructor.
            : isTopic && _FindTarget(creation) is ISimpleAssignmentOperation
                ? "in a static constructor, where the generated module cannot find it"
            : !_HasConstantName(creation) ? "with a name that is not a constant"
            : null;

        if (problem is not null)
        {
            var otherwise =
                isTopic || isDefinition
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

    /// <summary>Says why the name is refused when it is known to be null, empty, or white space.</summary>
    private static string? _FindBlankName(IObjectCreationOperation creation)
    {
        if (_FindArgument(creation, ordinal: 0)?.ConstantValue is not { HasValue: true, Value: var value })
        {
            return null;
        }

        return value is null ? "its name is null; pass a constant name"
            : value is string name && string.IsNullOrWhiteSpace(name)
                ? "its name is blank; pass a constant name with text"
            : null;
    }

    /// <summary>Says why a setting refuses its scope, when the scope is known and is no member of the enum.</summary>
    private static string? _FindRefusedScope(IObjectCreationOperation creation)
    {
        if (
            _FindArgument(creation, ordinal: 1) is not { Type: { TypeKind: TypeKind.Enum } scope } argument
            || argument.ConstantValue is not { HasValue: true, Value: { } value }
        )
        {
            return null;
        }

        foreach (var member in scope.GetMembers())
        {
            if (member is IFieldSymbol { HasConstantValue: true } field && value.Equals(field.ConstantValue))
            {
                return null;
            }
        }

        return $"its scope is not a member of '{scope.Name}'; pass one of its members";
    }

    /// <summary>
    /// Says why a topic refuses its name, when the name is known. A broker address is built from the name, so it allows only
    /// characters that every broker accepts.
    /// </summary>
    private static string? _FindRefusedMessageName(IObjectCreationOperation creation)
    {
        if (_FindArgument(creation, ordinal: 0)?.ConstantValue is not { HasValue: true, Value: string name })
        {
            return null;
        }

        if (name.Length > _MessageNameMaxLength)
        {
            return $"its name has {name.Length} characters; shorten it to {_MessageNameMaxLength}";
        }

        if (name[0] == '.' || name[name.Length - 1] == '.' || name.Contains(".."))
        {
            return $"its name '{name}' has an empty part; put text on both sides of every dot";
        }

        foreach (var character in name)
        {
            if (
                character
                is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-' or '_')
            )
            {
                return $"its name '{name}' contains '{character}'; use ASCII letters, digits, dots, hyphens, and underscores";
            }
        }

        return null;
    }

    /// <summary>Says why a key that takes no value refuses its name, when the name is known.</summary>
    private static string? _FindRefusedSeparator(IObjectCreationOperation creation)
    {
        if (
            _FindArgument(creation, ordinal: 0)?.ConstantValue is not { HasValue: true, Value: string name }
            || name.IndexOf(':') < 0
        )
        {
            return null;
        }

        return $"it takes no key, so its name cannot contain ':'; name it '{name.Replace(':', '.')}', or declare a key type";
    }

    /// <summary>Says why a key cannot be formed: the function that formats it is null, or is missing and needed.</summary>
    private static string? _FindRefusedFormatter(
        IObjectCreationOperation creation,
        INamedTypeSymbol type,
        KeyDeclarationTypes keys
    )
    {
        var isPassed = creation.Constructor is not { Parameters.Length: 1 };

        if (isPassed && _FindArgument(creation, ordinal: 1)?.ConstantValue is not { HasValue: true, Value: null })
        {
            return null;
        }

        var keyType = type.TypeArguments[0];
        var hasTextForm = keys.HasTextForm(keyType);

        if (!isPassed && hasTextForm)
        {
            return null;
        }

        var keyName = keyType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        return hasTextForm
            ? $"the function that formats its key is null; remove the argument, because '{keyName}' has a text form of its own"
            : $"'{keyName}' has no text form of its own; pass a function that formats it as the second argument";
    }

    private static string _GetKeyedName(INamedTypeSymbol type)
    {
        return string.Equals(type.Name, "CacheEntry", StringComparison.Ordinal)
            ? "CacheEntry<TKey, TValue>"
            : "LockKey<TKey>";
    }

    private static bool _IsStaticReadonlyField(IObjectCreationOperation creation)
    {
        return _FindTarget(creation) switch
        {
            IFieldInitializerOperation { InitializedFields: { Length: > 0 } fields } => _IsStaticReadonly(fields[0]),
            // The compiler allows this only in the static constructor, which runs once.
            ISimpleAssignmentOperation { Target: IFieldReferenceOperation target } => _IsStaticReadonly(target.Field),
            _ => false,
        };
    }

    /// <summary>Finds what takes the created key, behind any conversion.</summary>
    private static IOperation? _FindTarget(IObjectCreationOperation creation)
    {
        var parent = creation.Parent;

        while (parent is IConversionOperation)
        {
            parent = parent.Parent;
        }

        return parent;
    }

    private static bool _IsStaticReadonly(IFieldSymbol field)
    {
        return field is { IsStatic: true, IsReadOnly: true };
    }

    private static bool _HasConstantName(IObjectCreationOperation creation)
    {
        // Code that does not compile yet has its own error.
        return _FindArgument(creation, ordinal: 0) is null or IInvalidOperation or { ConstantValue.HasValue: true };
    }

    /// <summary>Finds an argument by its parameter, because named arguments may be written in any order.</summary>
    private static IOperation? _FindArgument(IObjectCreationOperation creation, int ordinal)
    {
        foreach (var argument in creation.Arguments)
        {
            if (argument.Parameter?.Ordinal == ordinal)
            {
                return argument.Value;
            }
        }

        return null;
    }
}
