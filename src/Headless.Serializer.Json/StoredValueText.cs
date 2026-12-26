// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Serializer;

/// <summary>The text a typed value has in a store of strings, shared by the setting and feature value stores.</summary>
/// <remarks>
/// A string is stored as it is and every other type as JSON, so a value that an administrator typed and one that code
/// wrote have the same bytes.
/// </remarks>
internal static class StoredValueText
{
    /// <summary>Returns the text to store, or <see langword="null"/> when <paramref name="value"/> is null.</summary>
    public static string? Write<T>(T value, JsonSerializerOptions options)
    {
        return value switch
        {
            null => null,
            string text => text,
            _ => JsonSerializer.Serialize(value, options),
        };
    }

    /// <summary>
    /// Reads what <see cref="Write{T}"/> stored, and names the owner of a text that is not a <typeparamref name="T"/>.
    /// </summary>
    /// <param name="text">The stored text, or <see langword="null"/> when nothing is stored.</param>
    /// <param name="options">The options the value was written with.</param>
    /// <param name="ownerKind">What the value belongs to, such as <c>setting</c>.</param>
    /// <param name="ownerName">The name of the owner.</param>
    /// <param name="value">The value, when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="false"/> when the text holds no value: it is absent, blank, or a JSON null.</returns>
    /// <exception cref="InvalidOperationException">
    /// The text is not a <typeparamref name="T"/>. The exception leaves the text out, because it may be a secret.
    /// </exception>
    public static bool TryRead<T>(
        string? text,
        JsonSerializerOptions options,
        string ownerKind,
        string ownerName,
        [MaybeNullWhen(false)] out T value
    )
    {
        try
        {
            return _TryRead(text, options, out value);
        }
        catch (Exception e) when (e is not NotSupportedException)
        {
#pragma warning disable MA0054 // The error of a reader or a custom converter can quote the text, and the text may be a secret.
            throw new InvalidOperationException(
                $"The stored value of the {ownerKind} '{ownerName}' is not a valid {typeof(T).Name}."
            );
#pragma warning restore MA0054
        }
    }

    private static bool _TryRead<T>(string? text, JsonSerializerOptions options, [MaybeNullWhen(false)] out T value)
    {
        value = default;

        if (text is null)
        {
            return false;
        }

        if (typeof(T) == typeof(string))
        {
            value = (T)(object)text;

            return true;
        }

        // A JSON setter wrote this for a missing value. A plain boolean refuses it instead, because its default may be
        // true.
        if (typeof(T) != typeof(bool) && text.AsSpan().Trim() is "null")
        {
            return false;
        }

        if (typeof(T) == typeof(bool) || typeof(T) == typeof(bool?))
        {
            // JSON accepts lower case only, and an administrator may have typed "True". Blank reads as false, never as a
            // default that could be true.
            var flag =
                !string.IsNullOrWhiteSpace(text)
                && (
                    bool.TryParse(text, out var parsed) ? parsed : throw new JsonException("The text is not a boolean.")
                );

            value = (T)(object)flag;

            return true;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        value = JsonSerializer.Deserialize<T>(text, options);

        return value is not null;
    }
}
