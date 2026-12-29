// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;

namespace Headless.Modules.Generator.Jobs;

/// <summary>
/// Writes one deterministic example value of a request shape. It fills every member, keeps a number or a length inside
/// the declared bounds, and ends a self-reference with an empty array, an empty object, or <see langword="null"/>.
/// </summary>
internal static class JsonExampleWriter
{
    // An example is read by a person, so a huge declared minimum is not honored.
    private const int _MaxItems = 20;
    private const int _MaxTextLength = 256;

    public static string Write(RequestShapeDocument document)
    {
        var builder = new StringBuilder();
        _Append(builder, document.Root, document, []);

        return builder.ToString();
    }

    private static void _Append(
        StringBuilder builder,
        RequestShape shape,
        RequestShapeDocument document,
        HashSet<string> open
    )
    {
        if ((shape.Default ?? shape.Example) is { } literal)
        {
            builder.Append(literal);

            return;
        }

        switch (shape.Kind)
        {
            case RequestShapeKind.Reference:
                if (!open.Add(shape.Reference!))
                {
                    builder.Append("null");

                    return;
                }

                _Append(builder, document.Definitions[shape.Reference!], document, open);
                open.Remove(shape.Reference!);
                break;
            case RequestShapeKind.String:
                JsonText.AppendString(builder, _Fit("string", shape));
                break;
            case RequestShapeKind.Integer:
            case RequestShapeKind.Number:
                builder.Append(_Bounded(shape));
                break;
            case RequestShapeKind.Boolean:
                builder.Append("false");
                break;
            case RequestShapeKind.Enum:
                builder.Append(shape.EnumValues.Count > 0 ? shape.EnumValues[0].Key : "0");
                break;
            case RequestShapeKind.Array:
                builder.Append('[');

                if (!_Closes(shape.Item!, open))
                {
                    // As few items as the bounds allow, but one where the array may hold any.
                    var count = Math.Min(Math.Max(shape.MinItems ?? 1, 1), shape.MaxItems ?? int.MaxValue);

                    for (var index = 0; index < Math.Min(count, _MaxItems); index++)
                    {
                        if (index > 0)
                        {
                            builder.Append(',');
                        }

                        _Append(builder, shape.Item!, document, open);
                    }
                }

                builder.Append(']');
                break;
            case RequestShapeKind.Map:
                builder.Append('{');

                if (!_Closes(shape.Item!, open) && shape.MaxProperties != 0)
                {
                    builder.Append("\"key\":");
                    _Append(builder, shape.Item!, document, open);
                }

                builder.Append('}');
                break;
            case RequestShapeKind.Object:
                builder.Append('{');

                for (var index = 0; index < shape.Properties.Count; index++)
                {
                    if (index > 0)
                    {
                        builder.Append(',');
                    }

                    JsonText.AppendString(builder, shape.Properties[index].Name);
                    builder.Append(':');
                    _Append(builder, shape.Properties[index].Shape, document, open);
                }

                builder.Append('}');
                break;
        }
    }

    // Whether writing the element would reopen a type that is already being written.
    private static bool _Closes(RequestShape item, HashSet<string> open) =>
        item.Kind == RequestShapeKind.Reference && open.Contains(item.Reference!);

    private static string _Fit(string value, RequestShape shape)
    {
        if (shape.MinLength is { } minimum && value.Length < minimum)
        {
            value += new string('a', Math.Min(minimum, _MaxTextLength) - value.Length);
        }

        return shape.MaxLength is { } maximum && value.Length > maximum ? value.Substring(0, maximum) : value;
    }

    private static string _Bounded(RequestShape shape)
    {
        if (
            shape.Minimum is { } minimum
            && decimal.TryParse(minimum, NumberStyles.Float, CultureInfo.InvariantCulture, out var low)
            && low > 0
        )
        {
            return minimum;
        }

        return
            shape.Maximum is { } maximum
            && decimal.TryParse(maximum, NumberStyles.Float, CultureInfo.InvariantCulture, out var high)
            && high < 0
            ? maximum
            : "0";
    }
}
