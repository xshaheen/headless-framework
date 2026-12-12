// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless;

/// <summary>
/// An exception that signals an optimistic-concurrency version mismatch on a versioned write (for example
/// <c>SetVersionedAsync</c> in Settings, Features, or Permissions).
/// </summary>
/// <remarks>
/// <para>
/// Derives from <see cref="ConflictException"/> so callers catching <see cref="ConflictException"/> continue to
/// catch version mismatches.
/// </para>
/// <para>
/// The Headless API exception handler maps <see cref="VersionMismatchException"/> to HTTP 412
/// (<c>g:precondition_failed</c>) when the endpoint's <c>If-Match</c> check accepted the request's tag, and to HTTP
/// 409 carrying <see cref="ConflictException.Errors"/> otherwise.
/// </para>
/// </remarks>
[PublicAPI]
public class VersionMismatchException : ConflictException
{
    /// <summary>Initializes a version-mismatch exception from a single <see cref="ErrorDescriptor"/>.</summary>
    /// <param name="error">The descriptor identifying the version mismatch.</param>
    public VersionMismatchException(ErrorDescriptor error)
        : base(Argument.IsNotNull(error)) { }

    /// <summary>
    /// Initializes a version-mismatch exception from a single <see cref="ErrorDescriptor"/> and the underlying
    /// concurrency exception that caused it.
    /// </summary>
    /// <param name="error">The descriptor identifying the version mismatch.</param>
    /// <param name="inner">The underlying concurrency exception, such as <see cref="System.Data.DBConcurrencyException"/>.</param>
    public VersionMismatchException(ErrorDescriptor error, Exception? inner)
        : base(Argument.IsNotNull(error), inner) { }

    /// <summary>Initializes a derived version-mismatch exception with its own log message.</summary>
    /// <param name="message">The exception message, for logs; it never reaches the response.</param>
    /// <param name="errors">The descriptors written to the response's <c>errors</c> when answered as 409.</param>
    /// <param name="innerException">The underlying concurrency exception, if any.</param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> or <paramref name="errors"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    protected VersionMismatchException(
        string message,
        IReadOnlyList<ErrorDescriptor> errors,
        Exception? innerException = null
    )
        : base(message, errors, innerException) { }
}
