// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>Writes members as the source declares them, with compiler-generated code named after the member around it.</summary>
internal static class MemberNames
{
    /// <summary>Whether the compiler declared the type, as it does for closures and state machines.</summary>
    public static bool IsGenerated(Type type) =>
        type.Name is ['<', ..] && type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    public static string Of(CodeLocation location) =>
        location.Field is { } field ? $"{Of(field.DeclaringType!)}.{_Clean(field.Name)}" : Of(location.Method);

    /// <summary>The type whose source holds the method: the type around it for a closure, closed as the closure is.</summary>
    public static Type? WrittenTypeOf(MethodBase method)
    {
        var type = method.DeclaringType;

        while (type is { DeclaringType: { } outer } && IsGenerated(type))
        {
            // A nested type repeats the type parameters around it before its own.
            type =
                type.IsConstructedGenericType && outer.IsGenericTypeDefinition
                    ? outer.MakeGenericType(type.GetGenericArguments()[..outer.GetGenericArguments().Length])
                    : outer;
        }

        return type;
    }

    public static string Of(MethodBase method)
    {
        var type = WrittenTypeOf(method);
        var name = type is null ? null : Of(type);

        var member = _Clean(method.Name);

        // The lambda of a field's initializer is named after the constructor that runs it.
        return name is null ? member
            : member is "ctor" or "cctor" ? $"new {name}"
            : $"{name}.{member}";
    }

    public static string Of(Type type)
    {
        if (type.IsArray)
        {
            return $"{Of(type.GetElementType()!)}[]";
        }

        var outer = type is { IsNested: true, IsGenericParameter: false, DeclaringType: { } declaring }
            ? $"{Of(declaring)}."
            : string.Empty;
        var arity = type.Name.IndexOf('`', StringComparison.Ordinal);

        return arity < 0
            ? outer + type.Name
            : $"{outer}{type.Name.AsSpan(0, arity)}<{string.Join(", ", type.GetGenericArguments().Select(Of))}>";
    }

    private static string _Clean(string name)
    {
        // <Map>b__0_1 is a lambda in Map, <Map>g__Check|0_2 a local function in it, and <Name>k__BackingField a property.
        while (name is ['<', ..])
        {
            var depth = 0;
            var end = 0;

            for (; end < name.Length; end++)
            {
                depth += name[end] switch
                {
                    '<' => 1,
                    '>' => -1,
                    _ => 0,
                };

                if (depth == 0)
                {
                    break;
                }
            }

            name = name[1..Math.Min(end, name.Length)];
        }

        // The name of an explicit implementation starts with its interface.
        name = name[(name.AsSpan().LastIndexOf('.') + 1)..];

        return name.StartsWith("get_", StringComparison.Ordinal) || name.StartsWith("set_", StringComparison.Ordinal)
            ? name[4..]
            : name;
    }
}
