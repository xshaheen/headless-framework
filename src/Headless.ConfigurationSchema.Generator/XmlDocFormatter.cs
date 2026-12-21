// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Headless.ConfigurationSchema.Generator;

internal static class XmlDocFormatter
{
    public static string? GetSummary(ISymbol symbol)
    {
        var summaryElement = _FindSummaryElement(symbol);
        if (summaryElement is null)
        {
            return null;
        }

        var builder = new StringBuilder();
        _AppendFormattedContent(summaryElement, builder);

        var normalized = _NormalizeWhitespace(builder.ToString());
        return normalized.Length == 0 ? null : normalized;
    }

    private static XElement? _FindSummaryElement(ISymbol symbol, int depth = 0)
    {
        if (depth > 8)
        {
            return null;
        }

        var xml = symbol.GetDocumentationCommentXml(expandIncludes: true);
        if (!string.IsNullOrWhiteSpace(xml))
        {
            var root = _ParseXmlFragment(xml);
            var summary = root?.Element("summary");
            if (summary is not null)
            {
                return summary;
            }

            if (root?.Element("inheritdoc") is null)
            {
                return null;
            }
        }

        if (symbol is IPropertySymbol property)
        {
            if (property.OverriddenProperty is not null)
            {
                var inherited = _FindSummaryElement(property.OverriddenProperty, depth + 1);
                if (inherited is not null)
                {
                    return inherited;
                }
            }

            var baseType = property.ContainingType?.BaseType;
            while (baseType is not null && baseType.SpecialType != SpecialType.System_Object)
            {
                var baseProperty = baseType.GetMembers(property.Name).OfType<IPropertySymbol>().FirstOrDefault();

                if (baseProperty is not null)
                {
                    var inherited = _FindSummaryElement(baseProperty, depth + 1);
                    if (inherited is not null)
                    {
                        return inherited;
                    }
                }

                baseType = baseType.BaseType;
            }

            foreach (var iface in property.ContainingType?.AllInterfaces ?? [])
            {
                var ifaceProperty = iface.GetMembers(property.Name).OfType<IPropertySymbol>().FirstOrDefault();

                if (ifaceProperty is not null)
                {
                    var inherited = _FindSummaryElement(ifaceProperty, depth + 1);
                    if (inherited is not null)
                    {
                        return inherited;
                    }
                }
            }
        }
        else if (
            symbol is INamedTypeSymbol namedType
            && namedType.BaseType is { SpecialType: not SpecialType.System_Object }
        )
        {
            return _FindSummaryElement(namedType.BaseType, depth + 1);
        }

        return null;
    }

    private static XElement? _ParseXmlFragment(string xml)
    {
        var trimmed = xml.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        var content =
            trimmed.StartsWith("<member", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<doc", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : $"<member>{trimmed}</member>";

        try
        {
            return XDocument.Parse(content, LoadOptions.None).Root;
        }
#pragma warning disable ERP022 // Malformed XML doc fragments omit descriptions rather than failing schema generation.
        catch (Exception)
        {
            return null;
        }
#pragma warning restore ERP022
    }

    private static void _AppendFormattedContent(XContainer container, StringBuilder builder)
    {
        foreach (var node in container.Nodes())
        {
            switch (node)
            {
                case XText text:
                    builder.Append(text.Value);
                    break;

                case XElement element:
                    _AppendElement(element, builder);
                    break;
            }
        }
    }

    private static void _AppendElement(XElement element, StringBuilder builder)
    {
        var name = element.Name.LocalName;

        if (
            string.Equals(name, "see", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "seealso", StringComparison.OrdinalIgnoreCase)
        )
        {
            var inner = element.Value;
            if (!string.IsNullOrWhiteSpace(inner))
            {
                builder.Append(inner);
                return;
            }

            var langword = element.Attribute("langword")?.Value;
            if (!string.IsNullOrWhiteSpace(langword))
            {
                builder.Append(langword);
                return;
            }

            var cref = element.Attribute("cref")?.Value;
            if (!string.IsNullOrWhiteSpace(cref))
            {
                builder.Append(_FormatCref(cref));
                return;
            }

            var href = element.Attribute("href")?.Value;
            if (!string.IsNullOrWhiteSpace(href))
            {
                builder.Append(href);
            }

            return;
        }

        if (
            string.Equals(name, "paramref", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "typeparamref", StringComparison.OrdinalIgnoreCase)
        )
        {
            var refName = element.Attribute("name")?.Value;
            if (!string.IsNullOrWhiteSpace(refName))
            {
                builder.Append(refName);
            }

            return;
        }

        if (string.Equals(name, "para", StringComparison.OrdinalIgnoreCase))
        {
            if (builder.Length > 0 && !char.IsWhiteSpace(builder[^1]))
            {
                builder.Append(' ');
            }

            _AppendFormattedContent(element, builder);

            if (builder.Length > 0 && !char.IsWhiteSpace(builder[^1]))
            {
                builder.Append(' ');
            }

            return;
        }

        _AppendFormattedContent(element, builder);
    }

    private static string _FormatCref(string cref)
    {
        var value = cref;
        var kind = '\0';

        if (value.Length > 2 && value[1] == ':')
        {
            kind = value[0];
            value = value[2..];
        }

        var parenIndex = value.IndexOf('(', StringComparison.Ordinal);
        if (parenIndex >= 0)
        {
            value = value[..parenIndex];
        }

        var segments = value.Split('.');
        if (segments.Length == 0)
        {
            return value;
        }

        // Preserve Type.Member for fields (such as enum values) and simple name for types/properties.
        if (kind == 'F' && segments.Length >= 2)
        {
            return $"{_StripGenericArity(segments[^2])}.{_StripGenericArity(segments[^1])}";
        }

        return _StripGenericArity(segments[^1]);
    }

    private static string _StripGenericArity(string identifier)
    {
        var backtick = identifier.IndexOf('`', StringComparison.Ordinal);
        return backtick >= 0 ? identifier[..backtick] : identifier;
    }

    private static string _NormalizeWhitespace(string text)
    {
        var builder = new StringBuilder(text.Length);
        var previousWasWhitespace = false;

        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasWhitespace && builder.Length > 0)
                {
                    builder.Append(' ');
                    previousWasWhitespace = true;
                }
            }
            else
            {
                builder.Append(ch);
                previousWasWhitespace = false;
            }
        }

        if (builder.Length > 0 && builder[^1] == ' ')
        {
            builder.Length--;
        }

        return builder.ToString();
    }
}
