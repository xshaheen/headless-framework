// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// Describes a single error with a machine-readable <see cref="Code"/>, a human-readable <see cref="Message"/>, and an
/// optional bag of <see cref="Params"/> used to format the message.
/// </summary>
[PublicAPI]
public sealed class ErrorDescriptor
{
    /// <summary>Initializes a new <see cref="ErrorDescriptor"/> without parameters.</summary>
    /// <param name="code">A distinct code indicating the cause of the error.</param>
    /// <param name="message">A human-readable message describing the error.</param>
    public ErrorDescriptor(string code, [LocalizationRequired] string message)
        : this(code, message, (Dictionary<string, object?>?)null) { }

    /// <summary>Initializes a new <see cref="ErrorDescriptor"/> with an initial set of parameters.</summary>
    /// <param name="code">A distinct code indicating the cause of the error.</param>
    /// <param name="message">A human-readable message describing the error.</param>
    /// <param name="paramsDictionary">
    ///     Parameter values related to the error, copied into the descriptor's parameter bag.
    ///     Keys are compared case-insensitively.
    /// </param>
    public ErrorDescriptor(
        string code,
        [LocalizationRequired] string message,
        IReadOnlyDictionary<string, object?> paramsDictionary
    )
        : this(code, message, new Dictionary<string, object?>(paramsDictionary.Count, StringComparer.OrdinalIgnoreCase))
    {
        foreach (var (key, value) in paramsDictionary)
        {
            _params![_Key(key)] = value;
        }
    }

    /// <summary>Initializes a new <see cref="ErrorDescriptor"/> with tuple parameters.</summary>
    /// <param name="code">A distinct code indicating the cause of the error.</param>
    /// <param name="message">A human-readable message describing the error.</param>
    /// <param name="parameters">
    ///     Parameter values related to the error, copied into the descriptor's parameter bag.
    ///     Keys are compared case-insensitively.
    /// </param>
    public ErrorDescriptor(
        string code,
        [LocalizationRequired] string message,
        params ReadOnlySpan<(string Key, object? Value)> parameters
    )
        : this(code, message, _CreateParams(parameters)) { }

    // Takes ownership of the dictionary. A caller outside this type binds to the public overload, which copies it.
    private ErrorDescriptor(string code, string message, Dictionary<string, object?>? ownedParams)
    {
        Code = code;
        Message = message;
        _params = ownedParams;
    }

    private readonly Dictionary<string, object?>? _params;

    /// <summary>A distinct code indicating the cause of the error.</summary>
    public string Code { get; }

    /// <summary>A human-readable message describing the error.</summary>
    public string Message { get; }

    /// <summary>
    /// Object containing parameter values related to the error. Keys are stored camelCase (<c>MinLength</c> becomes
    /// <c>minLength</c>) and compared case-insensitively.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, object?>? Params => _params;

    /// <summary>
    /// Returns a new <see cref="ErrorDescriptor"/> with the given parameter added or overwritten.
    /// The current instance is not modified.
    /// </summary>
    /// <param name="key">The parameter key. Keys are compared case-insensitively.</param>
    /// <param name="value">The parameter value.</param>
    /// <returns>A new <see cref="ErrorDescriptor"/> carrying the updated parameter bag.</returns>
    [Pure]
    public ErrorDescriptor WithParam(string key, object? value)
    {
        var copy = _params is null
            ? new Dictionary<string, object?>(1, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(_params, StringComparer.OrdinalIgnoreCase);

        copy[_Key(key)] = value;

        return new ErrorDescriptor(Code, Message, copy);
    }

    /// <summary>
    /// Returns a new <see cref="ErrorDescriptor"/> with the given parameters merged in.
    /// The current instance is not modified.
    /// </summary>
    /// <param name="values">The parameters to merge. Existing keys (compared case-insensitively) are overwritten.</param>
    /// <returns>
    /// A new <see cref="ErrorDescriptor"/> carrying the merged parameters, or this instance when
    /// <paramref name="values"/> is empty.
    /// </returns>
    [Pure]
    public ErrorDescriptor WithParams(IReadOnlyDictionary<string, object?> values)
    {
        if (values.Count == 0)
        {
            return this;
        }

        var copy = _params is null
            ? new Dictionary<string, object?>(values.Count, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(_params, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in values)
        {
            copy[_Key(key)] = value;
        }

        return new ErrorDescriptor(Code, Message, copy);
    }

    // Params go out in HTTP error responses, whose member names are camelCase, and the web JSON options write dictionary
    // keys as given; naming them here keeps the response shape whichever options serialize the body.
    private static string _Key(string key) => JsonNamingPolicy.CamelCase.ConvertName(key);

    private static Dictionary<string, object?>? _CreateParams(ReadOnlySpan<(string Key, object? Value)> parameters)
    {
        if (parameters.IsEmpty)
        {
            return null;
        }

        var result = new Dictionary<string, object?>(parameters.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in parameters)
        {
            result[_Key(key)] = value;
        }

        return result;
    }

    /// <summary>Deconstructs the descriptor into its code and message.</summary>
    /// <param name="code">Receives the <see cref="Code"/>.</param>
    /// <param name="message">Receives the <see cref="Message"/>.</param>
    public void Deconstruct(out string code, out string message)
    {
        code = Code;
        message = Message;
    }

    /// <summary>Returns the descriptor formatted as <c>{Code}: {Message}</c>.</summary>
    public override string ToString()
    {
        return $"{Code}: {Message}";
    }
}
