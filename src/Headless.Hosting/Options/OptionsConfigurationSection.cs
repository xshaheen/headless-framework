// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Microsoft.Extensions.Options;

/// <summary>
/// Records the configuration section bound to a specific named (or default) options instance so
/// FluentValidation errors can report the configuration key and source instead of only the CLR type name.
/// </summary>
/// <param name="Name">The options instance's name.</param>
/// <param name="Path">The section's full path.</param>
/// <param name="Section">The bound section, or <see langword="null"/> when it is read from the host's configuration.</param>
/// <param name="Property">
/// The only property whose keys the section holds, or <see langword="null"/> when it holds the keys of every property.
/// </param>
internal sealed record OptionsConfigurationSection<TOptions>(
    string Name,
    string Path,
    IConfigurationSection? Section,
    string? Property = null
)
    where TOptions : class
{
    /// <summary>Whether a key of this section sets the property a validation error names.</summary>
    public bool Holds(string propertyName)
    {
        return Property is null || propertyName.StartsWith($"{Property}.", StringComparison.Ordinal);
    }
}

/// <summary>
/// Records a bound section beside its <see cref="OptionsConfigurationSection{TOptions}"/> whatever its options type, so
/// one check can enumerate every section the host binds.
/// </summary>
/// <param name="Path">The section's full path.</param>
/// <param name="Section">The bound section, or <see langword="null"/> when it is read from the host's configuration.</param>
/// <param name="OptionsType">
/// The options type that declares the section's keys, or <see langword="null"/> when its public properties do not list
/// them, so the section's keys cannot be checked.
/// </param>
internal sealed record BoundConfigurationSection(
    string Path,
    IConfigurationSection? Section,
    [property: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    [param: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
        Type? OptionsType
);

/// <summary>
/// Formats FluentValidation options failures using the bound configuration section key and source provenance
/// when available, falling back cleanly when no section is bound or the property path cannot map to a config key.
/// </summary>
internal static class OptionsConfigurationKeyFormatter
{
    public static string FormatFailure(
        string? sectionPath,
        IConfigurationSection? boundSection,
        IConfigurationRoot? configurationRoot,
        string optionTypeName,
        string? optionName,
        string? propertyName,
        string errorMessage
    )
    {
        var hasOptionName = !string.IsNullOrEmpty(optionName);

        if (string.IsNullOrEmpty(sectionPath))
        {
            var typeLabel = hasOptionName ? $"{optionTypeName}[{optionName}]" : optionTypeName;
            var memberLabel = string.IsNullOrEmpty(propertyName) ? typeLabel : $"{typeLabel}.{propertyName}";
            return $"Property {memberLabel}: {errorMessage}";
        }

        if (string.IsNullOrWhiteSpace(propertyName))
        {
            var suffix = hasOptionName ? $" (instance '{optionName}')" : string.Empty;
            return $"Configuration section '{sectionPath}'{suffix}: {errorMessage}";
        }

        if (_TryMapPropertyPath(sectionPath, propertyName, boundSection, out var fullKey, out var relativeKey))
        {
            var provenance = _DescribeProvenance(fullKey, relativeKey, boundSection, configurationRoot);
            var details = _FormatDetails(hasOptionName ? $"instance '{optionName}'" : null, provenance);
            return $"Configuration key '{fullKey}'{details}: {errorMessage}";
        }

        var unmappableDetails = _FormatDetails(propertyName, hasOptionName ? $"instance '{optionName}'" : null);
        return $"Configuration section '{sectionPath}'{unmappableDetails}: {errorMessage}";
    }

    internal static string Format(
        string? sectionPath,
        string optionTypeName,
        string? propertyName,
        IConfigurationSection? boundSection = null
    )
    {
        if (string.IsNullOrEmpty(sectionPath))
        {
            return string.IsNullOrEmpty(propertyName) ? optionTypeName : $"{optionTypeName}.{propertyName}";
        }

        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return sectionPath;
        }

        return _TryMapPropertyPath(sectionPath, propertyName, boundSection, out var fullKey, out _)
            ? fullKey
            : $"{sectionPath} ({propertyName})";
    }

    private static string _FormatDetails(string? first, string? second)
    {
        return (first, second) switch
        {
            (not null, not null) => $" ({first}, {second})",
            (not null, null) => $" ({first})",
            (null, not null) => $" ({second})",
            _ => string.Empty,
        };
    }

    private static string? _DescribeProvenance(
        string fullKey,
        string relativeKey,
        IConfigurationSection? boundSection,
        IConfigurationRoot? configurationRoot
    )
    {
        var keySection = boundSection?.GetSection(relativeKey);
        var hasSectionValue = keySection?.Value is not null;

        if (DescribeSource(fullKey, keySection, configurationRoot) is { } source)
        {
            return source;
        }

        if (keySection is null)
        {
            return null;
        }

        if (hasSectionValue || _HasAnyChildren(keySection))
        {
            return null;
        }

        return $"not set; env: {_ToEnvironmentVariableKey(fullKey)}";
    }

    /// <summary>
    /// Names the source that supplies <paramref name="fullKey"/>, never its value, or returns <see langword="null"/>
    /// when no provider of the host's configuration supplies it.
    /// </summary>
    internal static string? DescribeSource(
        string fullKey,
        IConfigurationSection? keySection,
        IConfigurationRoot? configurationRoot
    )
    {
        if (configurationRoot is null)
        {
            return null;
        }

        var providers = configurationRoot.Providers.ToList();

        for (var i = providers.Count - 1; i >= 0; i--)
        {
            var provider = providers[i];

            if (!provider.TryGet(fullKey, out var providerValue))
            {
                continue;
            }

            // When the options were bound to a standalone section not backed by DI's root,
            // avoid attributing a different value to DI's provider.
            return keySection is null || string.Equals(providerValue, keySection.Value, StringComparison.Ordinal)
                ? _DescribeProvider(provider, fullKey)
                : null;
        }

        return null;
    }

    private static string _DescribeProvider(IConfigurationProvider provider, string fullKey)
    {
        var typeName = provider.GetType().Name;
        var text = provider.ToString();

        if (string.Equals(typeName, "EnvironmentVariablesConfigurationProvider", StringComparison.Ordinal))
        {
            var prefix = _ExtractSingleQuotedAfter(text, "Prefix: '") ?? string.Empty;
            return $"from environment variable {prefix}{_ToEnvironmentVariableKey(fullKey)}";
        }

        if (string.Equals(typeName, "CommandLineConfigurationProvider", StringComparison.Ordinal))
        {
            return "from command line";
        }

        if (string.Equals(typeName, "MemoryConfigurationProvider", StringComparison.Ordinal))
        {
            return "from in-memory configuration";
        }

        if (string.Equals(typeName, "ChainedConfigurationProvider", StringComparison.Ordinal))
        {
            return "from chained configuration";
        }

        var filePath = _ExtractSingleQuotedAfter(text, " for '");

        if (!string.IsNullOrEmpty(filePath))
        {
            return $"from {filePath}";
        }

        if (
            !string.IsNullOrWhiteSpace(text)
            && !string.Equals(text, provider.GetType().FullName, StringComparison.Ordinal)
        )
        {
            return $"from {text}";
        }

        return $"from {typeName}";
    }

    private static string? _ExtractSingleQuotedAfter(string? text, string marker)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var markerIndex = text.IndexOf(marker, StringComparison.Ordinal);

        if (markerIndex < 0)
        {
            return null;
        }

        var start = markerIndex + marker.Length;
        var end = text.IndexOf('\'', start, StringComparison.Ordinal);

        return end < start ? null : text[start..end];
    }

    private static string _ToEnvironmentVariableKey(string configKey)
    {
        return configKey.Replace(ConfigurationPath.KeyDelimiter, "__", StringComparison.Ordinal);
    }

    private static bool _TryMapPropertyPath(
        string sectionPath,
        string propertyName,
        IConfigurationSection? boundSection,
        out string fullKey,
        out string relativeKey
    )
    {
        var relative = new StringBuilder(propertyName.Length);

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
                    fullKey = string.Empty;
                    relativeKey = string.Empty;
                    return false;
                }

                if (relative.Length > 0)
                {
                    relative.Append(':');
                }

                relative.Append(propertyName, segmentStart, i - segmentStart);
                expectSegment = false;
            }
            else if (propertyName[i] == '.')
            {
                i++;

                if (i >= length)
                {
                    fullKey = string.Empty;
                    relativeKey = string.Empty;
                    return false;
                }

                expectSegment = true;
            }
            else if (propertyName[i] == '[')
            {
                var parentRelativeKey = relative.ToString();

                i++;
                var indexStart = i;

                while (i < length && char.IsAsciiDigit(propertyName[i]))
                {
                    i++;
                }

                if (i == indexStart || i >= length || propertyName[i] != ']')
                {
                    fullKey = string.Empty;
                    relativeKey = string.Empty;
                    return false;
                }

                var indexEnd = i;
                i++; // consume ']'

                // FluentValidation's RuleForEach over IDictionary<,> emits `Dict[0].Key` / `Dict[0].Value`
                // (or `Dict[0].Value.Child`), where the numeric enumeration index is not a configuration key.
                if (i < length && propertyName[i] == '.' && _StartsWithDictionaryMember(propertyName, i + 1))
                {
                    fullKey = string.Empty;
                    relativeKey = string.Empty;
                    return false;
                }

                // RuleForEach over a dictionary's scalar entries emits `Dict[0]`; when the bound section
                // holds non-numeric child keys under `Dict`, avoid fabricating a nonexistent `Dict:0` key.
                if (boundSection is not null && _IsDictionarySection(boundSection, parentRelativeKey))
                {
                    fullKey = string.Empty;
                    relativeKey = string.Empty;
                    return false;
                }

                relative.Append(':');
                relative.Append(propertyName, indexStart, indexEnd - indexStart);
            }
            else
            {
                fullKey = string.Empty;
                relativeKey = string.Empty;
                return false;
            }
        }

        if (expectSegment)
        {
            fullKey = string.Empty;
            relativeKey = string.Empty;
            return false;
        }

        relativeKey = relative.ToString();
        fullKey = $"{sectionPath}:{relativeKey}";
        return true;
    }

    private static bool _IsDictionarySection(IConfigurationSection boundSection, string parentRelativeKey)
    {
        var parentSection = string.IsNullOrEmpty(parentRelativeKey)
            ? boundSection
            : boundSection.GetSection(parentRelativeKey);

        foreach (var child in parentSection.GetChildren())
        {
            if (!_IsAsciiNonNegativeInteger(child.Key))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _HasAnyChildren(IConfigurationSection section)
    {
        foreach (var _ in section.GetChildren())
        {
            return true;
        }

        return false;
    }

    private static bool _IsAsciiNonNegativeInteger(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }
        }

        return true;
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
