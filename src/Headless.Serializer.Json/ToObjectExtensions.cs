// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Headless.Primitives.Internal;

namespace Headless.Serializer;

/// <summary>
/// Extension methods that convert loosely-typed values (primitives, enums, and
/// <c>System.Text.Json</c> node types) to a requested target type.
/// </summary>
public static class ToObjectExtensions
{
    /// <summary>
    /// Converts <paramref name="obj"/> to <typeparamref name="T"/> using the most appropriate strategy for
    /// the runtime type of the value.
    /// </summary>
    /// <remarks>
    /// The first rule that fits decides:
    /// <list type="bullet">
    ///   <item><description>Target type <see cref="Guid"/> or <see cref="string"/> — via <see cref="System.ComponentModel.TypeDescriptor"/>, from the text of the value. The text of a JSON value is the content of a JSON string, or the JSON itself for anything else, <c>42</c> for a number. A JSON <see langword="null"/> has no text and follows the next rule.</description></item>
    ///   <item><description><see cref="System.Text.Json.JsonElement"/>, <see cref="System.Text.Json.JsonDocument"/>, <see cref="System.Text.Json.Nodes.JsonNode"/> — via <c>System.Text.Json</c> deserialization using <paramref name="options"/> (or <see cref="JsonConstants.DefaultInternalJsonOptions"/> when <see langword="null"/>), which decide how an enum is spelled.</description></item>
    ///   <item><description>Target enum types — via <see cref="Enum.Parse(Type, string)"/>.</description></item>
    ///   <item><description><see cref="IConvertible"/> — via <see cref="Convert.ChangeType(object, Type, IFormatProvider)"/> with <see cref="CultureInfo.InvariantCulture"/>. A <see cref="double"/> or <see cref="float"/> becomes the <see cref="decimal"/> its shortest text spells, <c>0.1</c> for <c>0.1d</c>.</description></item>
    ///   <item><description>Anything else — direct cast to <typeparamref name="T"/>.</description></item>
    /// </list>
    /// </remarks>
    /// <typeparam name="T">The target type.</typeparam>
    /// <param name="obj">
    /// The value to convert. Returns <see langword="default"/> when <see langword="null"/>, and for a
    /// <see cref="System.Text.Json.JsonElement"/> that holds no value.
    /// </param>
    /// <param name="options">
    /// Optional <see cref="JsonSerializerOptions"/> used when <paramref name="obj"/> is a JSON node type.
    /// Defaults to <see cref="JsonConstants.DefaultInternalJsonOptions"/>.
    /// </param>
    /// <returns>The converted value, or <see langword="default"/> when <paramref name="obj"/> is <see langword="null"/>.</returns>
    [RequiresUnreferencedCode("This method uses TypeDescriptor and JSON deserialization which require reflection.")]
    [RequiresDynamicCode("This method uses JSON deserialization which might require runtime code generation.")]
    public static T? To<T>(this object? obj, JsonSerializerOptions? options = null)
    {
        if (obj is null or JsonElement { ValueKind: JsonValueKind.Undefined })
        {
            return default;
        }

        var baseType = typeof(T);
        var underlyingType = Nullable.GetUnderlyingType(baseType) ?? baseType;

        if ((underlyingType == typeof(Guid) || underlyingType == typeof(string)) && _GetText(obj) is { } sourceText)
        {
            return (T?)TypeDescriptor.GetConverter(typeof(T)).ConvertFromInvariantString(sourceText);
        }

        // The JSON types come before the enum branch, so the options decide how an enum is spelled.
        switch (obj)
        {
            case JsonElement element:
                return element.Deserialize<T>(options ?? JsonConstants.DefaultInternalJsonOptions);
            case JsonDocument document:
                return document.Deserialize<T>(options ?? JsonConstants.DefaultInternalJsonOptions);
            case JsonNode node:
                return node.Deserialize<T>(options ?? JsonConstants.DefaultInternalJsonOptions);
        }

        if (underlyingType.IsEnum)
        {
            var text = Convert.ToString(obj, CultureInfo.InvariantCulture);
            Debug.Assert(text is not null);

            return (T?)Enum.Parse(underlyingType, text);
        }

        return obj is IConvertible ? (T)InvariantConvert.ChangeType(obj, underlyingType) : (T)obj;
    }

    // JsonDocument inherits ToString() from object, which names the type, and a JSON null prints as an empty string.
    private static string? _GetText(object value)
    {
        return value switch
        {
            JsonDocument document => _GetText(document.RootElement),
            JsonElement { ValueKind: JsonValueKind.Null } => null,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement element => element.GetRawText(),
            JsonValue node when node.TryGetValue<string>(out var text) => text,
            JsonNode node => _GetText(JsonElement.Parse(node.ToJsonString())),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        };
    }
}
