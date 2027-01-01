// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Headless.Primitives.Generator;

namespace Headless.Api;

/// <summary>Finds the value a Headless primitive (a type implementing <c>IPrimitive&lt;T&gt;</c>) is written as in JSON.</summary>
internal static class PrimitiveValueType
{
    // An OpenAPI document asks for every schema node, so the interface scan runs once per type.
    private static readonly ConcurrentDictionary<Type, Type?> _ValueTypes = new();

    /// <summary>The type of the innermost value of a primitive, or <see langword="null"/> for any other type.</summary>
    public static Type? Of(Type type) => _ValueTypes.GetOrAdd(type, _Find);

    // A primitive may wrap another primitive (Price : IPrimitive<Amount>); its JSON is the innermost value's.
    private static Type? _Find(Type type)
    {
        var valueType = DirectOf(type);

        while (valueType is not null && DirectOf(valueType) is { } inner)
        {
            valueType = inner;
        }

        return valueType;
    }

    /// <summary>The type a primitive wraps, itself maybe a primitive, or <see langword="null"/> for any other type.</summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:Unrecognized reflection pattern",
        Justification = "A trimmed interface list only hides a primitive, which is then treated as an ordinary type."
    )]
    public static Type? DirectOf(Type type)
    {
        if (!typeof(IPrimitive).IsAssignableFrom(type))
        {
            return null;
        }

        foreach (var contract in type.GetInterfaces())
        {
            if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IPrimitive<>))
            {
                return contract.GetGenericArguments()[0];
            }
        }

        return null;
    }
}
