// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.Json.Serialization;

namespace Headless.Primitives.Internal;

internal static class ExtraPropertyEnum
{
    // The bag does not know which naming the serializer that stored it used: camelCase, a host's snake_case or kebab-case,
    // or a [JsonStringEnumMemberName]. Exact [JsonStringEnumMemberName] matches take precedence over case-insensitive
    // C# member names (matching System.Text.Json's JsonStringEnumConverter).
    public static object Parse(Type enumType, string text)
    {
        var names = Enum.GetNames(enumType);

        if (_FindDeclaredMember(enumType, names, text) is { } declared)
        {
            return Enum.Parse(enumType, declared, ignoreCase: false);
        }

        if (text.Contains(',', StringComparison.Ordinal))
        {
            var resolved = string.Join(',', text.Split(',').Select(part => _ResolvePart(enumType, names, part.Trim())));

            return Enum.Parse(enumType, resolved, ignoreCase: true);
        }

        if (Enum.TryParse(enumType, text, ignoreCase: true, out var value))
        {
            return value;
        }

        var memberName = _FindSeparatorlessMember(names, text) ?? text;

        return Enum.Parse(enumType, memberName, ignoreCase: true);
    }

    private static string _ResolvePart(Type enumType, string[] names, string part)
    {
        if (_FindDeclaredMember(enumType, names, part) is { } declared)
        {
            return declared;
        }

        if (Enum.TryParse(enumType, part, ignoreCase: true, out _))
        {
            return part;
        }

        return _FindSeparatorlessMember(names, part) ?? part;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:RequiresDynamicallyAccessedMembers",
        Justification = "The trimmer keeps every field of an enum type it keeps."
    )]
    private static string? _FindDeclaredMember(Type enumType, string[] names, string text)
    {
        return Array.Find(names, name =>
            string.Equals(
                enumType.GetField(name)?.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name,
                text,
                StringComparison.Ordinal
            )
        );
    }

    private static string? _FindSeparatorlessMember(string[] names, string text)
    {
        var matches = Array.FindAll(names, name =>
            string.Equals(_WithoutSeparators(name), _WithoutSeparators(text), StringComparison.OrdinalIgnoreCase)
        );

        // Two members that differ only in separators leave the text ambiguous.
        return matches is [var match] ? match : null;
    }

    private static string _WithoutSeparators(string name) =>
        name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
}
