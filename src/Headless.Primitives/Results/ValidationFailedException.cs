// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>A <see cref="ValidationError"/> thrown instead of returned: the input broke a rule of one or more fields. Answers
/// HTTP 422.</summary>
/// <remarks>
/// FluentValidation's own <c>ValidationException</c>, which its <c>ValidateAndThrow</c> raises, answers the same way.
/// </remarks>
/// <param name="error">The error to throw.</param>
/// <param name="message">The text for the logs, or <see langword="null"/> for the code and message of <paramref name="error"/>.</param>
/// <param name="innerException">The exception that caused this failure, if any.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
[PublicAPI]
public class ValidationFailedException(ValidationError error, string? message = null, Exception? innerException = null)
    : ErrorException(error, message, innerException)
{
    /// <summary>The descriptors of each field that broke a rule, by field name, from the thrown <see cref="ValidationError"/>.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> Errors => ((ValidationError)Error).Errors;
}
