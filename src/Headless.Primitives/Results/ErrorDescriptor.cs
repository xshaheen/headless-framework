// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// Describes a single error with a machine-readable <see cref="Code"/>, a human-readable <see cref="Description"/>,
/// a <see cref="Severity"/>, and an optional bag of <see cref="Params"/> used to format the description.
/// </summary>
[PublicAPI]
public sealed class ErrorDescriptor
{
    /// <summary>Initializes a new <see cref="ErrorDescriptor"/> without parameters.</summary>
    /// <param name="code">A distinct code indicating the cause of the error.</param>
    /// <param name="description">A human-readable description of the error.</param>
    /// <param name="severity">The severity of the error. Defaults to <see cref="ValidationSeverity.Error"/>.</param>
    public ErrorDescriptor(
        string code,
        [LocalizationRequired] string description,
        ValidationSeverity severity = ValidationSeverity.Error
    )
    {
        Code = code;
        Description = description;
        Severity = severity;
    }

    /// <summary>Initializes a new <see cref="ErrorDescriptor"/> with an initial set of parameters.</summary>
    /// <param name="code">A distinct code indicating the cause of the error.</param>
    /// <param name="description">A human-readable description of the error.</param>
    /// <param name="paramsDictionary">
    ///     Parameter values related to the error, copied into the descriptor's parameter bag.
    ///     Keys are compared case-insensitively.
    /// </param>
    /// <param name="severity">The severity of the error. Defaults to <see cref="ValidationSeverity.Error"/>.</param>
    public ErrorDescriptor(
        string code,
        [LocalizationRequired] string description,
        IReadOnlyDictionary<string, object?> paramsDictionary,
        ValidationSeverity severity = ValidationSeverity.Error
    )
    {
        Code = code;
        Description = description;
        Severity = severity;
        _params = new Dictionary<string, object?>(paramsDictionary.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in paramsDictionary)
        {
            _params[_Key(key)] = value;
        }
    }

    /// <summary>Initializes a new <see cref="ErrorDescriptor"/> with parameters supplied as a contiguous span.</summary>
    /// <param name="code">A distinct code indicating the cause of the error.</param>
    /// <param name="description">A human-readable description of the error.</param>
    /// <param name="parameters">
    ///     Parameter values related to the error, copied into the descriptor's parameter bag.
    ///     Keys are compared case-insensitively.
    /// </param>
    /// <param name="severity">The severity of the error. Defaults to <see cref="ValidationSeverity.Error"/>.</param>
    public ErrorDescriptor(
        string code,
        [LocalizationRequired] string description,
        ReadOnlySpan<(string Key, object? Value)> parameters,
        ValidationSeverity severity = ValidationSeverity.Error
    )
        : this(code, description, severity)
    {
        _params = _CreateParams(parameters);
    }

    /// <summary>Initializes a new <see cref="ErrorDescriptor"/> with one or more tuple parameters.</summary>
    /// <param name="code">A distinct code indicating the cause of the error.</param>
    /// <param name="description">A human-readable description of the error.</param>
    /// <param name="parameter">The first parameter related to the error.</param>
    /// <param name="additionalParameters">Additional parameters related to the error.</param>
    public ErrorDescriptor(
        string code,
        [LocalizationRequired] string description,
        (string Key, object? Value) parameter,
        params ReadOnlySpan<(string Key, object? Value)> additionalParameters
    )
        : this(code, description, ValidationSeverity.Error, parameter, additionalParameters) { }

    /// <summary>Initializes a new <see cref="ErrorDescriptor"/> with a severity and one or more tuple parameters.</summary>
    /// <param name="code">A distinct code indicating the cause of the error.</param>
    /// <param name="description">A human-readable description of the error.</param>
    /// <param name="severity">The severity of the error.</param>
    /// <param name="parameter">The first parameter related to the error.</param>
    /// <param name="additionalParameters">Additional parameters related to the error.</param>
    public ErrorDescriptor(
        string code,
        [LocalizationRequired] string description,
        ValidationSeverity severity,
        (string Key, object? Value) parameter,
        params ReadOnlySpan<(string Key, object? Value)> additionalParameters
    )
        : this(code, description, severity)
    {
        _params = _CreateParams(parameter, additionalParameters);
    }

    private ErrorDescriptor(
        string code,
        string description,
        ValidationSeverity severity,
        Dictionary<string, object?>? paramsDictionary
    )
    {
        Code = code;
        Description = description;
        Severity = severity;
        _params = paramsDictionary;
    }

    private readonly Dictionary<string, object?>? _params;

    /// <summary>A distinct code indicating the cause of the error.</summary>
    public string Code { get; private init; }

    /// <summary>A human-readable description of the error.</summary>
    public string Description { get; private init; }

    /// <summary>The severity of the error.</summary>
    [JsonIgnore]
    public ValidationSeverity Severity { get; private init; }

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

        return new ErrorDescriptor(Code, Description, Severity, copy);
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

        return new ErrorDescriptor(Code, Description, Severity, copy);
    }

    // Params go out in HTTP error responses, whose member names are camelCase, and the web JSON options write dictionary
    // keys as given; naming them here keeps the response shape whichever options serialize the descriptor.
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

    private static Dictionary<string, object?> _CreateParams(
        (string Key, object? Value) parameter,
        ReadOnlySpan<(string Key, object? Value)> additionalParameters
    )
    {
        var result = new Dictionary<string, object?>(1 + additionalParameters.Length, StringComparer.OrdinalIgnoreCase)
        {
            [_Key(parameter.Key)] = parameter.Value,
        };

        foreach (var (key, value) in additionalParameters)
        {
            result[_Key(key)] = value;
        }

        return result;
    }

    /// <summary>Deconstructs the descriptor into its code, description, and severity.</summary>
    /// <param name="code">Receives the <see cref="Code"/>.</param>
    /// <param name="description">Receives the <see cref="Description"/>.</param>
    /// <param name="severity">Receives the <see cref="Severity"/>.</param>
    public void Deconstruct(out string code, out string description, out ValidationSeverity severity)
    {
        code = Code;
        description = Description;
        severity = Severity;
    }

    /// <summary>Returns the descriptor formatted as <c>{Code}: {Description}</c>.</summary>
    public override string ToString()
    {
        return $"{Code}: {Description}";
    }
}

/// <summary>The severity assigned to an <see cref="ErrorDescriptor"/>.</summary>
[PublicAPI]
public enum ValidationSeverity
{
    /// <summary>Informational message; does not indicate a failure.</summary>
    Information = 0,

    /// <summary>A warning that does not by itself block the operation.</summary>
    Warning = 1,

    /// <summary>An error indicating the operation failed validation.</summary>
    Error = 2,
}
