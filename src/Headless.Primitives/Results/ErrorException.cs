// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Primitives;

/// <summary>
/// An <see cref="Primitives.Error"/> thrown instead of returned. Every error kind has its own derived type to catch by
/// name; a <see cref="CustomError"/> is thrown as this type.
/// </summary>
/// <remarks>
/// <para>
/// Throw the error itself: <c>throw Error.Conflict("order:closed", "...")</c> raises a <see cref="ConflictException"/>.
/// Add a cause or a message for the logs with <see cref="Error.ToException"/>. The constructor is for derived types.
/// </para>
/// <para>
/// Derive from the kind that fits to give a failure its own type. The API exception handler answers it with the
/// response its error gets when an endpoint returns it, so the derived type needs no exception handler of its own.
/// </para>
/// </remarks>
/// <param name="error">The error to throw.</param>
/// <param name="message">
/// The text for the logs, which never reaches a response, or <see langword="null"/> for the code and message of
/// <paramref name="error"/>.
/// </param>
/// <param name="innerException">The exception that caused this failure, if any.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
[PublicAPI]
public class ErrorException(Error error, string? message = null, Exception? innerException = null)
    : Exception(message, innerException),
        IHasError
{
    private string? _message = message;

    /// <summary>The error that was thrown.</summary>
    /// <remarks>
    /// The exceptions of the common kinds expose what the kind adds, such as <see cref="ConflictException.Errors"/>. Match on
    /// the error's type to read the rest: <c>exception.Error is TooManyRequestsError { Limit: var limit }</c>.
    /// </remarks>
    // Declared as Error on every derived type too: a narrower override named Error would hide the Error class there, and
    // a derived exception could not call Error.Conflict(...) in its constructor.
    public Error Error { get; } = Argument.IsNotNull(error);

    /// <summary>The text for the logs: the one the exception was given, else the code and message of its error.</summary>
    // Built on the first read: most of these exceptions are caught and answered without anyone reading the text.
    public override string Message => _message ??= _Describe(Error);

    // An error that lists several descriptors has a summary for a message, which would leave the log without the reasons.
    private static string _Describe(Error error)
    {
        var summary = $"{error.Code}: {error.Message}";

        return error switch
        {
            ConflictError { Errors.Count: > 1 } conflict => _Join(summary, conflict.Errors.Select(x => x.ToString())),
            ValidationError validation => _Join(
                summary,
                validation.Errors.SelectMany(field => field.Value.Select(x => $"{field.Key}: {x}"))
            ),
            _ => summary,
        };
    }

    private static string _Join(string summary, IEnumerable<string> reasons)
    {
        return string.Join($"{Environment.NewLine}-- ", reasons.Prepend(summary));
    }
}
