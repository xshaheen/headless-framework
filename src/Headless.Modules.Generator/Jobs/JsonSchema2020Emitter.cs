// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;

namespace Headless.Modules.Generator.Jobs;

/// <summary>Writes a request shape as a compact, deterministic JSON Schema 2020-12 document.</summary>
internal static class JsonSchema2020Emitter
{
    private const string _Dialect = "https://json-schema.org/draft/2020-12/schema";

    public static string Emit(RequestShapeDocument document)
    {
        var builder = new StringBuilder();
        builder.Append("{\"$schema\":\"").Append(_Dialect).Append('"');
        _AppendMembers(builder, document.Root);

        if (document.Definitions.Count > 0)
        {
            builder.Append(",\"$defs\":{");
            var first = true;

            foreach (var definition in document.Definitions)
            {
                if (!first)
                {
                    builder.Append(',');
                }

                first = false;
                JsonText.AppendString(builder, definition.Key);
                builder.Append(':');
                _AppendNode(builder, definition.Value);
            }

            builder.Append('}');
        }

        builder.Append('}');

        return builder.ToString();
    }

    private static void _AppendNode(StringBuilder builder, RequestShape shape)
    {
        var start = builder.Length;
        builder.Append('{');
        _AppendMembers(builder, shape);

        // _AppendMembers leads every member with a comma, for the root that already wrote "$schema".
        if (builder.Length > start + 1)
        {
            builder.Remove(start + 1, 1);
        }

        builder.Append('}');
    }

    private static void _AppendMembers(StringBuilder builder, RequestShape shape)
    {
        switch (shape.Kind)
        {
            case RequestShapeKind.Reference:
                var reference = JsonText.String("#/$defs/" + shape.Reference);
                builder.Append(
                    shape.Nullable
                        ? ",\"anyOf\":[{\"$ref\":" + reference + "},{\"type\":\"null\"}]"
                        : ",\"$ref\":" + reference
                );
                break;
            case RequestShapeKind.String:
                _AppendType(builder, "string", shape.Nullable);
                _AppendText(builder, "format", shape.Format);
                _AppendText(builder, "contentEncoding", shape.ContentEncoding);
                _AppendText(builder, "pattern", shape.Pattern);
                _AppendNumber(builder, "minLength", shape.MinLength);
                _AppendNumber(builder, "maxLength", shape.MaxLength);
                break;
            case RequestShapeKind.Integer:
                _AppendType(builder, "integer", shape.Nullable);
                _AppendLiteral(builder, "minimum", shape.Minimum);
                _AppendLiteral(builder, "maximum", shape.Maximum);
                break;
            case RequestShapeKind.Number:
                _AppendType(builder, "number", shape.Nullable);
                _AppendLiteral(builder, "minimum", shape.Minimum);
                _AppendLiteral(builder, "maximum", shape.Maximum);
                break;
            case RequestShapeKind.Boolean:
                _AppendType(builder, "boolean", shape.Nullable);
                break;
            case RequestShapeKind.Enum:
                _AppendEnum(builder, shape);
                break;
            case RequestShapeKind.Array:
                _AppendType(builder, "array", shape.Nullable);
                builder.Append(",\"items\":");
                _AppendNode(builder, shape.Item!);
                _AppendNumber(builder, "minItems", shape.MinItems);
                _AppendNumber(builder, "maxItems", shape.MaxItems);
                break;
            case RequestShapeKind.Map:
                _AppendType(builder, "object", shape.Nullable);
                builder.Append(",\"additionalProperties\":");
                _AppendNode(builder, shape.Item!);
                _AppendNumber(builder, "minProperties", shape.MinProperties);
                _AppendNumber(builder, "maxProperties", shape.MaxProperties);
                break;
            case RequestShapeKind.Object:
                _AppendType(builder, "object", shape.Nullable);
                _AppendObject(builder, shape);
                break;
        }

        _AppendLiteral(builder, "default", shape.Default);
    }

    private static void _AppendObject(StringBuilder builder, RequestShape shape)
    {
        builder.Append(",\"properties\":{");

        for (var index = 0; index < shape.Properties.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            JsonText.AppendString(builder, shape.Properties[index].Name);
            builder.Append(':');
            _AppendNode(builder, shape.Properties[index].Shape);
        }

        builder.Append('}');

        var required = shape.Properties.Where(static property => property.IsRequired).ToList();

        if (required.Count > 0)
        {
            builder.Append(",\"required\":[");
            builder.Append(string.Join(",", required.Select(static property => JsonText.String(property.Name))));
            builder.Append(']');
        }
    }

    // A number-written enum carries each member's name as the title of its value; a name-written one lists the names.
    private static void _AppendEnum(StringBuilder builder, RequestShape shape)
    {
        var isText =
            shape.EnumValues.Count > 0 && shape.EnumValues[0].Key.Length > 0 && shape.EnumValues[0].Key[0] == '"';
        _AppendType(builder, isText ? "string" : "integer", shape.Nullable);

        if (isText)
        {
            builder.Append(",\"enum\":[").Append(string.Join(",", shape.EnumValues.Select(static value => value.Key)));
            builder.Append(shape.Nullable ? ",null]" : "]");

            return;
        }

        if (shape.EnumValues.Count == 0)
        {
            return;
        }

        builder.Append(",\"oneOf\":[");
        builder.Append(
            string.Join(
                ",",
                shape.EnumValues.Select(static value =>
                    "{\"const\":" + value.Key + ",\"title\":" + JsonText.String(value.Value) + "}"
                )
            )
        );
        builder.Append(shape.Nullable ? ",{\"type\":\"null\"}]" : "]");
    }

    private static void _AppendType(StringBuilder builder, string type, bool nullable)
    {
        builder.Append(nullable ? ",\"type\":[\"" + type + "\",\"null\"]" : ",\"type\":\"" + type + "\"");
    }

    private static void _AppendText(StringBuilder builder, string name, string? value)
    {
        if (value is not null)
        {
            _AppendLiteral(builder, name, JsonText.String(value));
        }
    }

    private static void _AppendNumber(StringBuilder builder, string name, int? value)
    {
        if (value is { } number)
        {
            _AppendLiteral(builder, name, number.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void _AppendLiteral(StringBuilder builder, string name, string? literal)
    {
        if (literal is not null)
        {
            builder.Append(",\"").Append(name).Append("\":").Append(literal);
        }
    }
}
