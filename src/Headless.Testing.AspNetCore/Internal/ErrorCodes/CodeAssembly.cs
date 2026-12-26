// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Primitives;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>What the walk reads of one assembly. It holds for every host, so a test run reads each assembly once.</summary>
internal sealed class CodeAssembly
{
    private static readonly ConditionalWeakTable<Assembly, CodeAssembly> _Assemblies = [];

    private readonly ConcurrentDictionary<CodeLocation, MethodFacts> _facts = [];
    private readonly Lazy<Type[]> _types;
    private readonly Lazy<HashSet<Type>> _bases;
    private readonly Lazy<HashSet<Type>> _enumerated;
    private readonly Lazy<Dictionary<string, ResourceCatalogEntry>> _errors;

    private CodeAssembly(Assembly assembly)
    {
        _types = new(() => _LoadTypes(assembly));
        _bases = new(() => [.. Types.Select(static x => _DefinitionOf(x.BaseType)).OfType<Type>()]);
        _enumerated = new(() => [.. Types.SelectMany(_EnumeratedServices)]);
        _errors = new(() => _LoadErrors(assembly));
    }

    /// <summary>The types that can be loaded, private and generated ones included.</summary>
    public Type[] Types => _types.Value;

    /// <summary>The errors of the assembly's resource catalogs.</summary>
    public IReadOnlyCollection<ResourceCatalogEntry> Errors => _errors.Value.Values;

    public static CodeAssembly Of(Assembly assembly) => _Assemblies.GetValue(assembly, static x => new(x));

    public MethodFacts Read(CodeLocation location) => _facts.GetOrAdd(location, MethodReader.Read);

    /// <summary>Whether the assembly itself derives a type from <paramref name="type"/>.</summary>
    public bool HasDerived(Type type) => _bases.Value.Contains(_DefinitionOf(type)!);

    /// <summary>Whether a method or constructor takes every registration of <paramref name="service"/>.</summary>
    public bool TakesAll(Type service) =>
        _enumerated.Value.Contains(service) || _enumerated.Value.Contains(_DefinitionOf(service)!);

    /// <summary>Finds the catalog entry whose generated method, or its hand-written replacement, is meant.</summary>
    public static bool TryGetError(MethodBase method, [NotNullWhen(true)] out ResourceCatalogEntry? entry)
    {
        entry = null;

        if (
            method is not MethodInfo { IsStatic: true, ReturnType: var returned }
            || !returned.IsAssignableTo(typeof(Error))
            || method.DeclaringType is not { IsGenericType: false } type
        )
        {
            return false;
        }

        // OrderErrors.Payment.Declined has its code in OrderErrors.Codes.Payment.Declined.
        var group = string.Empty;

        for (; type.DeclaringType is { } outer; type = outer)
        {
            group = $".{type.Name}{group}";
        }

        // A hand-written method keeps the name and calls the generated one, which then starts with an underscore.
        var key = $"{type.FullName}.Codes{group}.{method.Name.TrimStart('_')}";

        return Of(type.Assembly)._errors.Value.TryGetValue(key, out entry);
    }

    private static Dictionary<string, ResourceCatalogEntry> _LoadErrors(Assembly assembly)
    {
        var errors = new Dictionary<string, ResourceCatalogEntry>(StringComparer.Ordinal);

        if (assembly.IsDynamic)
        {
            return errors;
        }

        foreach (var catalog in assembly.GetCustomAttributes<ResourceCatalogAttribute>())
        {
            foreach (var entry in catalog.CreateCatalog().Entries)
            {
                if (entry.Kind is ResourceCatalogKind.Error)
                {
                    errors.TryAdd(entry.QualifiedName, entry);
                }
            }
        }

        return errors;
    }

    private static Type[] _LoadTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            // A type whose optional dependency is not deployed cannot run in this host either.
            return [.. exception.Types.OfType<Type>()];
        }
    }

    // The service provider fills an IEnumerable<T> with every registration of T, and any other parameter with the last.
    private static IEnumerable<Type> _EnumeratedServices(Type type)
    {
        const BindingFlags declared =
            BindingFlags.Instance
            | BindingFlags.Static
            | BindingFlags.Public
            | BindingFlags.NonPublic
            | BindingFlags.DeclaredOnly;

        return type.GetConstructors(declared)
            .Concat<MethodBase>(type.GetMethods(declared))
            .SelectMany(_ParametersOf)
            .Select(static x => x.ParameterType)
            .Where(static x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .Select(static x =>
                _DefinitionOf(x.GetGenericArguments()[0]) is { } item && x.ContainsGenericParameters
                    ? item
                    : x.GetGenericArguments()[0]
            );
    }

    private static ParameterInfo[] _ParametersOf(MethodBase method)
    {
        try
        {
            return method.GetParameters();
        }
        catch (Exception exception) when (exception is IOException or TypeLoadException)
        {
            // A method whose optional dependency is not deployed cannot run in this host either.
            return [];
        }
    }

    private static Type? _DefinitionOf(Type? type) =>
        type is { IsGenericType: true } ? type.GetGenericTypeDefinition() : type;
}
