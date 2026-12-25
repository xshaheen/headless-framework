// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.Json.Serialization;

namespace Headless.Primitives.Internal;

internal static class ExtraPropertyEnum
{
    // The bag does not know which naming the serializer that stored it used: camelCase, a host's snake_case or kebab-case,
    // or a [JsonStringEnumMemberName]. The member name is tried first, then those spellings of it.
    public static object Parse(Type enumType, string text)
    {
        if (Enum.TryParse(enumType, text, ignoreCase: true, out var value))
        {
            return value;
        }

        var memberNames = _FindEnumMember(enumType, text)
            ?? string.Join(',', text.Split(',').Select(part => _FindEnumMember(enumType, part.Trim()) ?? part));

        return Enum.Parse(enumType, memberNames, ignoreCase: true);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:RequiresDynamicallyAccessedMembers",
        Justification = "The trimmer keeps every field of an enum type it keeps."
    )]
    private static string? _FindEnumMember(Type enumType, string text)
    {
        var names = Enum.GetNames(enumType);
        var declared = Array.Find(names, name =>
            string.Equals(
                enumType.GetField(name)?.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name,
                text,
                StringComparison.Ordinal
            )
        );

        if (declared is not null)
        {
            return declared;
        }

        var matches = Array.FindAll(names, name =>
            string.Equals(_WithoutSeparators(name), _WithoutSeparators(text), StringComparison.OrdinalIgnoreCase)
        );

        // Two members that differ only in separators leave the text ambiguous.
        return matches is [var match] ? match : null;
    }

    private static string _WithoutSeparators(string name) =>
        name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
}
