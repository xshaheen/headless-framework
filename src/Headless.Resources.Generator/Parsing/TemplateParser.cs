// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Generators;
using Microsoft.CodeAnalysis.CSharp;

namespace Headless.Resources.Generator.Parsing;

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

                if (isPluralCount && format is not null)
                {
                    var pluralFormatError = _ValidatePluralCountFormat(rawName!, format);
                    if (pluralFormatError is not null)
                    {
                        return new(template: null, pluralFormatError, invalidParamOutsideErrors: null);
                    }
                }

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

    private static string? _ValidatePluralCountFormat(string rawName, string format)
    {
        if (_TryParseStandardNumericFormat(format, out var spec, out var precision))
        {
            return char.ToUpperInvariant(spec) switch
            {
                'D' or 'X' or 'B' => null,
                'N' or 'F' or 'C' => precision == 0
                    ? null
                    : $"Format specifier '{format}' on plural count placeholder '{{{rawName}:{format}}}' can produce fractional digits, which contradicts integer CLDR plural selection; use '{spec}0' or 'D'.",
                'E' =>
                    $"Format specifier '{format}' on plural count placeholder '{{{rawName}:{format}}}' rounds or scales the value in scientific notation, which contradicts integer CLDR plural selection; use 'N0' or 'D'.",
                'P' =>
                    $"Format specifier '{format}' on plural count placeholder '{{{rawName}:{format}}}' scales the value and contradicts integer CLDR plural selection; use an integer format such as 'N0' or 'D'.",
                'G' => precision is null or 0 or >= 19
                    ? null
                    : $"Format specifier '{format}' on plural count placeholder '{{{rawName}:{format}}}' can produce fractional digits, which contradicts integer CLDR plural selection; use 'G', 'N0', or 'D'.",
                _ =>
                    $"Format specifier '{format}' is not a valid integer format for plural count placeholder '{{{rawName}:{format}}}'; use an integer format such as 'N0' or 'D'.",
            };
        }

        // Custom numeric format string: scan each ';' section outside escapes and quoted literals for decimal points,
        // scaling commas (',' after a digit placeholder with no later '0'/'#' in the section), percent/per-mille, or
        // scientific notation (E0 / E+0 / E-0).
        var sectionStart = 0;
        while (sectionStart <= format.Length)
        {
            var sectionEnd = _FindCustomSectionEnd(format, sectionStart);
            var sectionError = _ValidateCustomPluralCountSection(rawName, format, sectionStart, sectionEnd);
            if (sectionError is not null)
            {
                return sectionError;
            }

            if (sectionEnd >= format.Length)
            {
                break;
            }

            sectionStart = sectionEnd + 1;
        }

        return null;
    }

    private static int _FindCustomSectionEnd(string format, int start)
    {
        var i = start;
        while (i < format.Length)
        {
            var ch = format[i];
            if (ch == '\\')
            {
                i += 2;
                continue;
            }

            if (ch is '\'' or '"')
            {
                i = _SkipQuotedLiteral(format, i);
                continue;
            }

            if (ch == ';')
            {
                return i;
            }

            i++;
        }

        return format.Length;
    }

    private static string? _ValidateCustomPluralCountSection(string rawName, string format, int start, int end)
    {
        // Track the last unescaped digit placeholder ('0' or '#') in this section so we can distinguish group-separator
        // commas ('#,##0') from thousand-scaling commas ('0,', '#,##0,', '0,,K').
        var lastDigitIndex = -1;
        var i = start;
        while (i < end)
        {
            var ch = format[i];
            if (ch == '\\')
            {
                i += 2;
                continue;
            }

            if (ch is '\'' or '"')
            {
                i = _SkipQuotedLiteral(format, i);
                continue;
            }

            if (ch is '0' or '#')
            {
                lastDigitIndex = i;
            }

            i++;
        }

        var seenDigit = false;
        i = start;
        while (i < end)
        {
            var ch = format[i];
            if (ch == '\\')
            {
                i += 2;
                continue;
            }

            if (ch is '\'' or '"')
            {
                i = _SkipQuotedLiteral(format, i);
                continue;
            }

            if (ch is '0' or '#')
            {
                seenDigit = true;
                i++;
                continue;
            }

            if (ch == '.')
            {
                return $"Custom format specifier '{format}' on plural count placeholder '{{{rawName}:{format}}}' contains a decimal point '.', which contradicts integer CLDR plural selection; use an integer format such as '#,##0' or 'N0' (escape a literal period as '\\.').";
            }

            if (ch is '%' or '‰')
            {
                return $"Custom format specifier '{format}' on plural count placeholder '{{{rawName}:{format}}}' scales the value with '{ch}', which contradicts integer CLDR plural selection; escape a literal symbol with '\\' or quotes.";
            }

            if (ch == ',' && seenDigit && i > lastDigitIndex)
            {
                return $"Custom format specifier '{format}' on plural count placeholder '{{{rawName}:{format}}}' scales the value by 1,000 with a trailing ',', which contradicts integer CLDR plural selection; escape a literal comma with '\\,' or quotes.";
            }

            if (ch is 'E' or 'e' && _IsCustomExponentSpecifier(format, i, end))
            {
                return $"Custom format specifier '{format}' on plural count placeholder '{{{rawName}:{format}}}' uses scientific notation, which contradicts integer CLDR plural selection; use an integer format such as '#,##0' or 'N0'.";
            }

            i++;
        }

        return null;
    }

    private static int _SkipQuotedLiteral(string format, int quoteIndex)
    {
        var quote = format[quoteIndex];
        var i = quoteIndex + 1;
        while (i < format.Length && format[i] != quote)
        {
            i++;
        }

        return i < format.Length ? i + 1 : format.Length;
    }

    private static bool _IsCustomExponentSpecifier(string format, int index, int end)
    {
        var next = index + 1;
        if (next < end && format[next] is '+' or '-')
        {
            next++;
        }

        return next < end && format[next] == '0';
    }

    private static bool _TryParseStandardNumericFormat(string format, out char spec, out int? precision)
    {
        spec = default;
        precision = null;

        if (format.Length == 0)
        {
            return false;
        }

        var first = format[0];
        if (first is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z')))
        {
            return false;
        }

        if (format.Length == 1)
        {
            spec = first;
            return true;
        }

        for (var i = 1; i < format.Length; i++)
        {
            if (format[i] is < '0' or > '9')
            {
                return false;
            }
        }

        spec = first;
        precision = int.TryParse(
            format.Substring(1),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var parsedPrecision
        )
            ? parsedPrecision
            : int.MaxValue;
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
