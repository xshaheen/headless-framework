// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>A <see cref="NotFoundError"/> thrown instead of returned: the entity does not exist. Answers HTTP 404.</summary>
/// <remarks>
/// The response never carries the entity name or the key.
/// </remarks>
/// <param name="error">The error to throw.</param>
/// <param name="message">The text for the logs, or <see langword="null"/> for the code and message of <paramref name="error"/>.</param>
/// <param name="innerException">The exception that caused this failure, if any.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
[PublicAPI]
public class NotFoundException(NotFoundError error, string? message = null, Exception? innerException = null)
    : ErrorException(error, message, innerException);
