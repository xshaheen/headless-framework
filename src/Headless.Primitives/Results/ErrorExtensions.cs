// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Primitives;

/// <summary>Adds parameter values to an <see cref="Error"/> without losing its kind.</summary>
[PublicAPI]
public static class ErrorExtensions
{
    /// <summary>Copies the error with one value added to its <see cref="Error.Params"/>, or replaced.</summary>
    /// <typeparam name="TError">The kind of the error, which the copy keeps.</typeparam>
    /// <param name="error">The error to copy. It is not changed.</param>
    /// <param name="key">The name of the value, stored camelCase and compared case-insensitively.</param>
    /// <param name="value">The value.</param>
    /// <returns>The copy.</returns>
    [Pure]
    public static TError WithParam<TError>(this TError error, string key, object? value)
        where TError : Error
    {
        Argument.IsNotNull(error);
        Argument.IsNotNull(key);

        return error with
        {
            Params = ErrorParams.Merge(error.Params, [new(key, value)]),
        };
    }

    /// <summary>Copies the error with <paramref name="values"/> merged into its <see cref="Error.Params"/>.</summary>
    /// <typeparam name="TError">The kind of the error, which the copy keeps.</typeparam>
    /// <param name="error">The error to copy. It is not changed.</param>
    /// <param name="values">The values to add. One with an existing name, compared case-insensitively, replaces it.</param>
    /// <returns>The copy, or <paramref name="error"/> itself when <paramref name="values"/> is empty.</returns>
    [Pure]
    public static TError WithParams<TError>(this TError error, IReadOnlyDictionary<string, object?> values)
        where TError : Error
    {
        Argument.IsNotNull(error);
        Argument.IsNotNull(values);

        return values.Count == 0 ? error : error with { Params = ErrorParams.Merge(error.Params, values) };
    }
}
