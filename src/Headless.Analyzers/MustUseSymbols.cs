// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Headless.Analyzers;

/// <summary>
/// Resolves <c>Headless.Checks.MustUseAttribute</c> and task wrapper types for one compilation, caching symbol
/// lookups so silent calls allocate nothing after the first lookup.
/// </summary>
internal sealed class MustUseSymbols
{
    private const string _MustUseAttributeName = "Headless.Checks.MustUseAttribute";

    private static readonly string[] _TaskNames =
    [
        "System.Threading.Tasks.Task`1",
        "System.Threading.Tasks.ValueTask`1",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable`1",
    ];

    private static readonly string[] _PlainAwaitableNames =
    [
        "System.Threading.Tasks.Task",
        "System.Threading.Tasks.ValueTask",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable",
    ];

    private readonly INamedTypeSymbol _mustUseAttribute;
    private readonly ImmutableArray<INamedTypeSymbol> _tasks;
    private readonly ImmutableArray<INamedTypeSymbol> _plainAwaitables;
    private readonly INamedTypeSymbol? _plainTask;
    private readonly ConcurrentDictionary<INamedTypeSymbol, MustUseMark> _typeMarks = new(
        SymbolEqualityComparer.Default
    );
    private readonly ConcurrentDictionary<IMethodSymbol, MustUseMark> _methodMarks = new(
        SymbolEqualityComparer.Default
    );
    private readonly ConcurrentDictionary<INamedTypeSymbol, ImmutableArray<IMethodSymbol>> _interfaceMarkedMethods =
        new(SymbolEqualityComparer.Default);

    private MustUseSymbols(Compilation compilation, INamedTypeSymbol mustUseAttribute)
    {
        _mustUseAttribute = mustUseAttribute;
        _tasks = _Resolve(compilation, _TaskNames);
        _plainAwaitables = _Resolve(compilation, _PlainAwaitableNames);
        _plainTask = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
    }

    /// <summary>
    /// Resolves <c>MustUseAttribute</c>, or returns <see langword="null"/> when the compilation does not reference it.
    /// </summary>
    public static MustUseSymbols? Find(Compilation compilation)
    {
        return compilation.GetTypeByMetadataName(_MustUseAttributeName) is { } attribute
            ? new MustUseSymbols(compilation, attribute)
            : null;
    }

    /// <summary>
    /// Unwraps one task/awaitable layer from <paramref name="type"/> and returns the produced value type, or
    /// <see langword="null"/> when <paramref name="type"/> carries no value (<see langword="void"/>, plain
    /// <c>Task</c>, plain <c>ValueTask</c>, or an error type).
    /// </summary>
    public ITypeSymbol? UnwrapValueType(ITypeSymbol? type)
    {
        if (type is null || type.SpecialType == SpecialType.System_Void || type is IErrorTypeSymbol)
        {
            return null;
        }

        if (type is INamedTypeSymbol named)
        {
            if (named.Arity == 1 && _Contains(_tasks, named))
            {
                type = named.TypeArguments[0];

                if (type.SpecialType == SpecialType.System_Void || type is IErrorTypeSymbol)
                {
                    return null;
                }
            }
            else if (_Contains(_plainAwaitables, named))
            {
                return null;
            }
        }

        return type;
    }

    /// <summary>
    /// Resolves whether <paramref name="type"/> (or, for a task/awaitable, the value type it produces) is marked with
    /// <c>[MustUse]</c>, directly or through a base class or implemented interface.
    /// </summary>
    public bool TryGetTypeMustUse(ITypeSymbol? type, out ITypeSymbol? valueType, out MustUseMark mark)
    {
        var unwrapped = UnwrapValueType(type);

        if (unwrapped is null)
        {
            valueType = null;
            mark = MustUseMark.None;
            return false;
        }

        var resolved = _GetTypeMark(unwrapped);

        if (resolved.IsRequired)
        {
            valueType = unwrapped;
            mark = resolved;
            return true;
        }

        valueType = null;
        mark = MustUseMark.None;
        return false;
    }

    /// <summary>
    /// Resolves whether <paramref name="method"/> is marked with <c>[MustUse]</c>, directly or through an overridden
    /// base method or implemented interface method (including when <paramref name="receiverType"/> satisfies an
    /// interface using an inherited method from a base class).
    /// </summary>
    public MustUseMark GetMethodMark(IMethodSymbol method, ITypeSymbol? receiverType = null)
    {
        if (method.ReturnsVoid)
        {
            return MustUseMark.None;
        }

        var canonical = (method.ReducedFrom ?? method).OriginalDefinition;

        if (!_methodMarks.TryGetValue(canonical, out var mark))
        {
            mark = _ResolveMethodMark(canonical);
            _methodMarks.TryAdd(canonical, mark);
        }

        if (
            !mark.IsRequired
            && !canonical.IsStatic
            && canonical.DeclaredAccessibility == Accessibility.Public
            && receiverType is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } namedReceiver
            && !SymbolEqualityComparer.Default.Equals(namedReceiver.OriginalDefinition, canonical.ContainingType)
            && !namedReceiver.OriginalDefinition.AllInterfaces.IsEmpty
        )
        {
            return _FindImplicitInterfaceMark(namedReceiver.OriginalDefinition, canonical);
        }

        return mark;
    }

    /// <summary>Whether <paramref name="type"/> is the <c>Task</c> that carries no value.</summary>
    public bool IsPlainTask(ITypeSymbol? type) =>
        type is not null && SymbolEqualityComparer.Default.Equals(type, _plainTask);

    private MustUseMark _GetTypeMark(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named)
        {
            if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                return _GetTypeMark(named.TypeArguments[0]);
            }

            if (named.SpecialType != SpecialType.None)
            {
                return MustUseMark.None;
            }

            var definition = named.OriginalDefinition;

            if (_typeMarks.TryGetValue(definition, out var cached))
            {
                return cached;
            }

            var computed = _ResolveTypeMark(definition);
            _typeMarks.TryAdd(definition, computed);

            return computed;
        }

        if (type is ITypeParameterSymbol typeParameter)
        {
            var constraints = typeParameter.ConstraintTypes;
            MustUseMark fallback = default;

            for (var i = 0; i < constraints.Length; i++)
            {
                var constraintMark = _GetTypeMark(constraints[i]);

                if (constraintMark.IsRequired)
                {
                    if (constraintMark.Guidance is not null)
                    {
                        return constraintMark;
                    }

                    fallback = constraintMark;
                }
            }

            return fallback;
        }

        return MustUseMark.None;
    }

    private MustUseMark _ResolveTypeMark(INamedTypeSymbol definition)
    {
        if (_TryGetDirectMark(definition, out var direct))
        {
            return direct;
        }

        if (definition.BaseType is { SpecialType: SpecialType.None } baseType)
        {
            var baseMark = _GetTypeMark(baseType);

            if (baseMark.IsRequired)
            {
                return baseMark;
            }
        }

        var interfaces = definition.AllInterfaces;
        MustUseMark fallback = default;

        for (var i = 0; i < interfaces.Length; i++)
        {
            if (_TryGetDirectMark(interfaces[i].OriginalDefinition, out var interfaceMark))
            {
                if (interfaceMark.Guidance is not null)
                {
                    return interfaceMark;
                }

                fallback = interfaceMark;
            }
        }

        return fallback;
    }

    private MustUseMark _ResolveMethodMark(IMethodSymbol canonical)
    {
        if (_TryGetDirectMark(canonical, out var direct))
        {
            return direct;
        }

        if (
            canonical.PartialDefinitionPart is { } partialDefinition
            && _TryGetDirectMark(partialDefinition, out var partialMark)
        )
        {
            return partialMark;
        }

        if (canonical.OverriddenMethod is { } overridden)
        {
            var overriddenMark = GetMethodMark(overridden);

            if (overriddenMark.IsRequired)
            {
                return overriddenMark;
            }
        }

        var explicitImplementations = canonical.ExplicitInterfaceImplementations;
        MustUseMark fallback = default;

        for (var i = 0; i < explicitImplementations.Length; i++)
        {
            if (_TryGetDirectMark(explicitImplementations[i].OriginalDefinition, out var explicitMark))
            {
                if (explicitMark.Guidance is not null)
                {
                    return explicitMark;
                }

                fallback = explicitMark;
            }
        }

        if (fallback.IsRequired)
        {
            return fallback;
        }

        if (
            canonical.DeclaredAccessibility == Accessibility.Public
            && canonical.ContainingType is { TypeKind: TypeKind.Class or TypeKind.Struct } containingType
            && !containingType.AllInterfaces.IsEmpty
        )
        {
            return _FindImplicitInterfaceMark(containingType, canonical);
        }

        return fallback;
    }

    private MustUseMark _FindImplicitInterfaceMark(INamedTypeSymbol implementingType, IMethodSymbol canonical)
    {
        var interfaces = implementingType.AllInterfaces;
        MustUseMark fallback = default;

        for (var i = 0; i < interfaces.Length; i++)
        {
            var iface = interfaces[i];
            var markedMethods = _GetInterfaceMarkedMethods(iface.OriginalDefinition);

            if (markedMethods.IsEmpty)
            {
                continue;
            }

            for (var j = 0; j < markedMethods.Length; j++)
            {
                var markedMethod = markedMethods[j];

                if (
                    markedMethod.IsStatic != canonical.IsStatic
                    || markedMethod.Arity != canonical.Arity
                    || !string.Equals(markedMethod.Name, canonical.Name, StringComparison.Ordinal)
                )
                {
                    continue;
                }

                var ifaceMember = _FindInterfaceMember(iface, markedMethod);

                if (ifaceMember is null)
                {
                    continue;
                }

                var implementation = implementingType.FindImplementationForInterfaceMember(ifaceMember);

                if (
                    implementation is not null
                    && SymbolEqualityComparer.Default.Equals(implementation.OriginalDefinition, canonical)
                    && _TryGetDirectMark(markedMethod, out var interfaceMark)
                )
                {
                    if (interfaceMark.Guidance is not null)
                    {
                        return interfaceMark;
                    }

                    fallback = interfaceMark;
                }
            }
        }

        return fallback;
    }

    private ImmutableArray<IMethodSymbol> _GetInterfaceMarkedMethods(INamedTypeSymbol interfaceDefinition)
    {
        if (_interfaceMarkedMethods.TryGetValue(interfaceDefinition, out var cached))
        {
            return cached;
        }

        ImmutableArray<IMethodSymbol>.Builder? builder = null;
        var members = interfaceDefinition.GetMembers();

        for (var i = 0; i < members.Length; i++)
        {
            if (
                members[i] is IMethodSymbol { MethodKind: MethodKind.Ordinary, ReturnsVoid: false } method
                && _TryGetDirectMark(method, out _)
            )
            {
                builder ??= ImmutableArray.CreateBuilder<IMethodSymbol>();
                builder.Add(method);
            }
        }

        var result = builder is null ? [] : builder.ToImmutable();
        _interfaceMarkedMethods.TryAdd(interfaceDefinition, result);

        return result;
    }

    private static IMethodSymbol? _FindInterfaceMember(INamedTypeSymbol constructedInterface, IMethodSymbol definition)
    {
        if (SymbolEqualityComparer.Default.Equals(constructedInterface, constructedInterface.OriginalDefinition))
        {
            return definition;
        }

        var candidates = constructedInterface.GetMembers(definition.Name);

        for (var i = 0; i < candidates.Length; i++)
        {
            if (
                candidates[i] is IMethodSymbol candidate
                && SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, definition)
            )
            {
                return candidate;
            }
        }

        return null;
    }

    private bool _TryGetDirectMark(ISymbol symbol, out MustUseMark mark)
    {
        var attributes = symbol.GetAttributes();

        for (var i = 0; i < attributes.Length; i++)
        {
            var attribute = attributes[i];

            if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, _mustUseAttribute))
            {
                continue;
            }

            string? guidance = null;

            if (
                attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0].Value is string text
                && !string.IsNullOrWhiteSpace(text)
            )
            {
                guidance = text;
            }

            mark = new MustUseMark(isRequired: true, guidance);
            return true;
        }

        mark = MustUseMark.None;
        return false;
    }

    private static bool _Contains(ImmutableArray<INamedTypeSymbol> types, INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;

        for (var i = 0; i < types.Length; i++)
        {
            if (SymbolEqualityComparer.Default.Equals(types[i], definition))
            {
                return true;
            }
        }

        return false;
    }

    private static ImmutableArray<INamedTypeSymbol> _Resolve(Compilation compilation, string[] metadataNames)
    {
        var types = ImmutableArray.CreateBuilder<INamedTypeSymbol>(metadataNames.Length);

        for (var i = 0; i < metadataNames.Length; i++)
        {
            if (compilation.GetTypeByMetadataName(metadataNames[i]) is { } type)
            {
                types.Add(type);
            }
        }

        return types.ToImmutable();
    }
}
