// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;

namespace Microsoft.Extensions.Options;

/// <summary>
/// Records the configuration section path bound to a specific named (or default) options instance so
/// FluentValidation errors can report the exact configuration key instead of only the CLR type name.
/// </summary>
internal sealed record OptionsConfigurationSection<TOptions>(string Name, string Path)
    where TOptions : class;

/// <summary>
/// Maps a FluentValidation <c>PropertyName</c> onto a bound configuration section path using <c>:</c> separators,
/// falling back cleanly when no section path is known or when the property path cannot be represented as a config key.
/// </summary>
internal static class OptionsConfigurationKeyFormatter
{
    public static string Format(string? sectionPath, string optionTypeName, string? propertyName)
    {
        if (string.IsNullOrEmpty(sectionPath))
        {
            return string.IsNullOrEmpty(propertyName) ? optionTypeName : $"{optionTypeName}.{propertyName}";
        }

        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return sectionPath;
        }

        return _TryMapPropertyPath(sectionPath, propertyName) ?? $"{sectionPath} ({propertyName})";
    }

    private static string? _TryMapPropertyPath(string sectionPath, string propertyName)
    {
        var sb = new StringBuilder(sectionPath.Length + propertyName.Length + 1);
        sb.Append(sectionPath);

        var i = 0;
        var length = propertyName.Length;
        var expectSegment = true;

        while (i < length)
        {
            if (expectSegment)
            {
                var segmentStart = i;

                while (i < length && _IsIdentifierChar(propertyName[i]))
                {
                    i++;
                }

                if (i == segmentStart)
                {
                    return null;
                }

                sb.Append(':');
                sb.Append(propertyName, segmentStart, i - segmentStart);
                expectSegment = false;
            }
            else if (propertyName[i] == '.')
            {
                i++;

                if (i >= length)
                {
                    return null;
                }

                expectSegment = true;
            }
            else if (propertyName[i] == '[')
            {
                i++;
                var indexStart = i;

                while (i < length && char.IsAsciiDigit(propertyName[i]))
                {
                    i++;
                }

                if (i == indexStart || i >= length || propertyName[i] != ']')
                {
                    return null;
                }

                sb.Append(':');
                sb.Append(propertyName, indexStart, i - indexStart);
                i++; // consume ']'

                // FluentValidation's RuleForEach over IDictionary<,> emits `Dict[0].Key` / `Dict[0].Value`
                // (or `Dict[0].Value.Child`), where the numeric enumeration index is not a configuration key.
                if (i < length && propertyName[i] == '.' && _StartsWithDictionaryMember(propertyName, i + 1))
                {
                    return null;
                }
            }
            else
            {
                return null;
            }
        }

        return expectSegment ? null : sb.ToString();
    }

    private static bool _IsIdentifierChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static bool _StartsWithDictionaryMember(string propertyName, int startIndex)
    {
        return _MatchesMember(propertyName, startIndex, "Key") || _MatchesMember(propertyName, startIndex, "Value");
    }

    private static bool _MatchesMember(string propertyName, int startIndex, string member)
    {
        var remaining = propertyName.AsSpan(startIndex);

        if (!remaining.StartsWith(member, StringComparison.Ordinal))
        {
            return false;
        }

        return remaining.Length == member.Length || remaining[member.Length] is '.' or '[';
    }
}
