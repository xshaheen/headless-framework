// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis.CSharp;

namespace Headless.Generator.Resources.Parsing;

internal sealed class TemplateParseResult(
    ParsedTemplateModel? template,
    string? errorMessage,
    string? invalidParamOutsideErrors
)
{
    public ParsedTemplateModel? Template { get; } = template;
    public string? ErrorMessage { get; } = errorMessage;
    public string? InvalidParamOutsideErrors { get; } = invalidParamOutsideErrors;
}

/// <summary>
/// Parses named template placeholders (<c>{name}</c>, <c>{@param}</c>, <c>{name,alignment:format}</c>) and escaped
/// braces (<c>{{</c>, <c>}}</c>), validating syntax and format specifiers at compile time.
/// </summary>
internal static class TemplateParser
{
    public static TemplateParseResult Parse(string template, bool allowParamCapture, string? pluralParameterName = null)
    {
        var segments = new List<TemplateSegmentModel>();
        var parameters = new List<CatalogParameterModel>();
        var paramByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var rawNameByCamel = new Dictionary<string, string>(StringComparer.Ordinal);
        var literal = new StringBuilder();

        var i = 0;
        while (i < template.Length)
        {
            var ch = template[i];

            if (ch == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    literal.Append('{');
                    i += 2;
                    continue;
                }

                if (literal.Length > 0)
                {
                    segments.Add(
                        new TemplateSegmentModel(
                            IsPlaceholder: false,
                            literal.ToString(),
                            Alignment: null,
                            Format: null
                        )
                    );
                    literal.Clear();
                }

                var closeIndex = _FindClosingBrace(template, i + 1);
                if (closeIndex < 0)
                {
                    return new(
                        template: null,
                        $"Unclosed '{{' at index {i.ToString(CultureInfo.InvariantCulture)}.",
                        invalidParamOutsideErrors: null
                    );
                }

                var token = template.Substring(i + 1, closeIndex - i - 1);
                if (token.Length == 0)
                {
                    return new(
                        template: null,
                        "Empty placeholder '{}' is not allowed; use a named placeholder like '{name}'.",
                        invalidParamOutsideErrors: null
                    );
                }

                if (
                    !_TryParsePlaceholderToken(
                        token,
                        out var isParam,
                        out var rawName,
                        out var alignment,
                        out var format,
                        out var error
                    )
                )
                {
                    return new(template: null, error, invalidParamOutsideErrors: null);
                }

                if (isParam && !allowParamCapture)
                {
                    return new(template: null, errorMessage: null, rawName);
                }

                var camelName = ToCamelCase(rawName!);
                var isPluralCount =
                    pluralParameterName is not null
                    && string.Equals(camelName, pluralParameterName, StringComparison.Ordinal);

                if (paramByName.TryGetValue(camelName, out var existingIndex))
                {
                    var priorRawName = rawNameByCamel[camelName];
                    if (!string.Equals(priorRawName, rawName, StringComparison.Ordinal))
                    {
                        return new(
                            template: null,
                            $"Placeholders '{{{priorRawName}}}' and '{{{rawName}}}' both normalize to parameter '{camelName}'.",
                            invalidParamOutsideErrors: null
                        );
                    }

                    var existing = parameters[existingIndex];
                    if (existing.IsParam != isParam)
                    {
                        return new(
                            template: null,
                            $"Placeholder '{rawName}' appears both with and without '@' in the same template.",
                            invalidParamOutsideErrors: null
                        );
                    }
                }
                else
                {
                    var escaped = EscapeParameterName(camelName);
                    var genericType = "T" + ToPascalCase(camelName);
                    paramByName.Add(camelName, parameters.Count);
                    rawNameByCamel.Add(camelName, rawName!);
                    parameters.Add(
                        new CatalogParameterModel(camelName, escaped, genericType, isParam, isPluralCount, rawName!)
                    );
                }

                segments.Add(new TemplateSegmentModel(IsPlaceholder: true, camelName, alignment, format));
                i = closeIndex + 1;
                continue;
            }

            if (ch == '}')
            {
                if (i + 1 < template.Length && template[i + 1] == '}')
                {
                    literal.Append('}');
                    i += 2;
                    continue;
                }

                return new(
                    template: null,
                    $"Unmatched '}}' at index {i.ToString(CultureInfo.InvariantCulture)}; escape literal braces as '}}}}'.",
                    invalidParamOutsideErrors: null
                );
            }

            literal.Append(ch);
            i++;
        }

        if (literal.Length > 0)
        {
            segments.Add(
                new TemplateSegmentModel(IsPlaceholder: false, literal.ToString(), Alignment: null, Format: null)
            );
        }

        return new(
            new ParsedTemplateModel(template, segments.ToEquatableArray(), parameters.ToEquatableArray()),
            errorMessage: null,
            invalidParamOutsideErrors: null
        );
    }

    private static int _FindClosingBrace(string template, int startIndex)
    {
        for (var i = startIndex; i < template.Length; i++)
        {
            if (template[i] == '{')
            {
                return -1;
            }

            if (template[i] == '}')
            {
                return i;
            }
        }

        return -1;
    }

    private static bool _TryParsePlaceholderToken(
        string token,
        out bool isParam,
        out string? name,
        out int? alignment,
        out string? format,
        out string? error
    )
    {
        isParam = false;
        name = null;
        alignment = null;
        format = null;
        error = null;

        var span = token;
        if (span[0] == '@')
        {
            isParam = true;
            span = span.Substring(1);
            if (span.Length == 0)
            {
                error = "Placeholder '{@}' is missing a parameter name.";
                return false;
            }
        }

        var colonIndex = span.IndexOf(':');
        string head;
        if (colonIndex >= 0)
        {
            head = span.Substring(0, colonIndex);
            format = span.Substring(colonIndex + 1);
            if (format.Length == 0)
            {
                error = $"Placeholder '{{{token}}}' has an empty format specifier after ':'.";
                return false;
            }

            if (format.IndexOfAny(['\r', '\n', '{', '}']) >= 0)
            {
                error = $"Placeholder '{{{token}}}' has an invalid format specifier '{format}'.";
                return false;
            }
        }
        else
        {
            head = span;
        }

        var commaIndex = head.IndexOf(',');
        string rawName;
        if (commaIndex >= 0)
        {
            rawName = head.Substring(0, commaIndex);
            var alignmentText = head.Substring(commaIndex + 1).Trim();
            if (
                !int.TryParse(
                    alignmentText,
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out var parsedAlignment
                )
            )
            {
                error = $"Placeholder '{{{token}}}' has an invalid alignment '{alignmentText}'.";
                return false;
            }

            alignment = parsedAlignment;
        }
        else
        {
            rawName = head;
        }

        if (!IsValidPlaceholderIdentifier(rawName))
        {
            error =
                $"Placeholder name '{rawName}' is not a valid identifier; positional placeholders like '{{0}}' are not supported.";
            return false;
        }

        name = rawName;
        return true;
    }

    public static bool IsValidPlaceholderIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var first = name[0];
        if (first is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_'))
        {
            return false;
        }

        var hasLetterOrDigit = first != '_';
        for (var i = 1; i < name.Length; i++)
        {
            var c = name[i];
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
            {
                return false;
            }

            if (c != '_')
            {
                hasLetterOrDigit = true;
            }
        }

        return hasLetterOrDigit;
    }

    public static string ToPascalCase(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        var upperNext = true;

        foreach (var ch in input)
        {
            if (ch is '_' or '-' or '.' or ' ' or ':')
            {
                upperNext = true;
                continue;
            }

            if (!char.IsLetterOrDigit(ch))
            {
                upperNext = true;
                continue;
            }

            sb.Append(upperNext ? char.ToUpperInvariant(ch) : ch);
            upperNext = false;
        }

        if (sb.Length == 0)
        {
            return string.Empty;
        }

        if (!SyntaxFacts.IsIdentifierStartCharacter(sb[0]))
        {
            sb.Insert(0, '_');
        }

        return sb.ToString();
    }

    public static string ToCamelCase(string input)
    {
        var pascal = ToPascalCase(input);
        if (pascal.Length == 0)
        {
            return string.Empty;
        }

        if (pascal[0] == '_')
        {
            return pascal;
        }

        if (pascal.Length == 1)
        {
            return char.ToLowerInvariant(pascal[0]).ToString();
        }

        return char.ToLowerInvariant(pascal[0]) + pascal.Substring(1);
    }

    public static string ToSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length + 4);

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch is '-' or ' ' or '.')
            {
                if (sb.Length > 0 && sb[sb.Length - 1] != '_')
                {
                    sb.Append('_');
                }

                continue;
            }

            if (char.IsUpper(ch))
            {
                if (sb.Length > 0 && sb[sb.Length - 1] != '_' && !char.IsUpper(input[i - 1]))
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    public static string EscapeParameterName(string name)
    {
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    }

    public static string EscapeIdentifier(string name)
    {
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    }
}
