// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>An <see cref="UnauthenticatedError"/> thrown instead of returned: the caller is not signed in. Answers HTTP 401.</summary>
/// <param name="error">The error to throw.</param>
/// <param name="message">The text for the logs, or <see langword="null"/> for the code and message of <paramref name="error"/>.</param>
/// <param name="innerException">The exception that caused this failure, if any.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
[PublicAPI]
public class UnauthenticatedException(
    UnauthenticatedError error,
    string? message = null,
    Exception? innerException = null
) : ErrorException(error, message, innerException);
