// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// An <see cref="InvalidRequestError"/> thrown instead of returned: the request itself could not be read. Answers HTTP 400.
/// </summary>
/// <param name="error">The error to throw.</param>
/// <param name="message">The text for the logs, or <see langword="null"/> for the code and message of <paramref name="error"/>.</param>
/// <param name="innerException">The exception that caused this failure, if any.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
[PublicAPI]
public class InvalidRequestException(
    InvalidRequestError error,
    string? message = null,
    Exception? innerException = null
) : ErrorException(error, message, innerException);
