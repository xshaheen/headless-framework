// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;

namespace Headless.Primitives;

/// <summary>
/// The values of <see cref="Error.Params"/>: a private copy that no caller can change through a cast, because a catalog
/// shares one error instance between every request.
/// </summary>
internal sealed class ErrorParams : ReadOnlyDictionary<string, object?>
{
    private ErrorParams(Dictionary<string, object?> owned)
        : base(owned) { }

    /// <summary>Copies <paramref name="values"/>, unless they already are such a copy.</summary>
    public static ErrorParams? From(IReadOnlyDictionary<string, object?>? values)
    {
        return values switch
        {
            null or { Count: 0 } => null,
            ErrorParams owned => owned,
            _ => Merge(current: null, values),
        };
    }

    public static ErrorParams From(ReadOnlySpan<(string Key, object? Value)> values)
    {
        var copy = new Dictionary<string, object?>(values.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in values)
        {
            copy[_Name(key)] = value;
        }

        return new ErrorParams(copy);
    }

    public static ErrorParams Merge(
        IReadOnlyDictionary<string, object?>? current,
        IEnumerable<KeyValuePair<string, object?>> added
    )
    {
        var copy = new Dictionary<string, object?>(current ?? Empty, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in added)
        {
            copy[_Name(key)] = value;
        }

        return new ErrorParams(copy);
    }

    // Params go out in HTTP error responses, whose member names are camelCase, and the web JSON options write dictionary
    // keys as given; naming them here keeps the response shape whichever options serialize the body.
    private static string _Name(string key) => JsonNamingPolicy.CamelCase.ConvertName(key);
}
