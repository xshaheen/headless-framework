// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>A <see cref="PreconditionFailedError"/> thrown instead of returned: a precondition the request sent did not hold, such
/// as <c>If-None-Match: *</c> on a create whose resource already exists. Answers HTTP 412.</summary>
/// <remarks>
/// Throw it only for a precondition the request carried. A conflict the client did not guard with a precondition header,
/// such as a duplicate value on another unique key, is a <see cref="ConflictException"/>.
/// </remarks>
/// <param name="error">The error to throw.</param>
/// <param name="message">The text for the logs, or <see langword="null"/> for the code and message of <paramref name="error"/>.</param>
/// <param name="innerException">The exception that caused this failure, if any.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
[PublicAPI]
public class PreconditionFailedException(
    PreconditionFailedError error,
    string? message = null,
    Exception? innerException = null
) : ErrorException(error, message, innerException);
