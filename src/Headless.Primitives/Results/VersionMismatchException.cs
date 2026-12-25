// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// A versioned write lost to another writer, for example <c>SetVersionedAsync</c> in Settings, Features, or Permissions.
/// </summary>
/// <remarks>
/// It is a <see cref="ConflictException"/>, so catching that type catches a version mismatch too. The API exception
/// handler answers HTTP 412 (<c>g:precondition_failed</c>) when the endpoint's <c>If-Match</c> check accepted the
/// request's tag, and HTTP 409 with <see cref="ConflictError.Errors"/> otherwise.
/// </remarks>
/// <param name="error">The error to throw.</param>
/// <param name="message">The text for the logs, or <see langword="null"/> for the code and message of <paramref name="error"/>.</param>
/// <param name="innerException">The concurrency exception that caused this failure, if any.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
[PublicAPI]
public class VersionMismatchException(ConflictError error, string? message = null, Exception? innerException = null)
    : ConflictException(error, message, innerException);
