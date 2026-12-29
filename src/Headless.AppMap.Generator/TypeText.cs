// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection.Metadata;

namespace Headless.AppMap.Generator;

/// <summary>Writes a type as C# does, with its namespace: <c>Orders.Page&lt;int?&gt;</c>.</summary>
/// <remarks>The host checks write a type in the same way, so a name in a build error is a name in the map.</remarks>
internal static class TypeText
{
    public static string Of(TypeName type)
    {
        if (type.IsArray)
        {
            // C# writes the outer array first, and metadata writes it last.
            var ranks = "";

            for (; type.IsArray; type = type.GetElementType())
            {
                ranks += $"[{new string(',', type.GetArrayRank() - 1)}]";
            }

            return Of(type) + ranks;
        }

        if (type.IsPointer)
        {
            return Of(type.GetElementType()) + "*";
        }

        if (!type.IsConstructedGenericType)
        {
            return _KeywordOf(type.FullName) ?? _Definition(type, arguments: null);
        }

        var arguments = type.GetGenericArguments();
        var definition = type.GetGenericTypeDefinition();

        return string.Equals(definition.FullName, "System.Nullable`1", StringComparison.Ordinal)
            ? Of(arguments[0]) + "?"
            : _Definition(definition, new Queue<TypeName>(arguments));
    }

    // Metadata puts the arguments of every enclosing type behind the last name, and C# puts each one where it belongs.
    // Without arguments the type is open, as in typeof(Page<>).
    private static string _Definition(TypeName type, Queue<TypeName>? arguments)
    {
        var text = type.IsNested ? _Definition(type.DeclaringType!, arguments) + "." : "";
        var name = type.IsNested ? type.Name : type.FullName;
        var tick = name.LastIndexOf('`', StringComparison.Ordinal);

        if (tick < 0 || !int.TryParse(name.AsSpan(tick + 1), CultureInfo.InvariantCulture, out var arity))
        {
            return text + TypeName.Unescape(name);
        }

        var written = arguments is null
            ? new string(',', arity - 1)
            : string.Join(", ", Enumerable.Range(0, arity).Select(_ => Of(arguments.Dequeue())));

        return $"{text}{TypeName.Unescape(name[..tick])}<{written}>";
    }

    private static string? _KeywordOf(string name) =>
        name switch
        {
            "System.Boolean" => "bool",
            "System.Byte" => "byte",
            "System.SByte" => "sbyte",
            "System.Int16" => "short",
            "System.UInt16" => "ushort",
            "System.Int32" => "int",
            "System.UInt32" => "uint",
            "System.Int64" => "long",
            "System.UInt64" => "ulong",
            "System.IntPtr" => "nint",
            "System.UIntPtr" => "nuint",
            "System.Single" => "float",
            "System.Double" => "double",
            "System.Decimal" => "decimal",
            "System.Char" => "char",
            "System.String" => "string",
            "System.Object" => "object",
            _ => null,
        };
}
