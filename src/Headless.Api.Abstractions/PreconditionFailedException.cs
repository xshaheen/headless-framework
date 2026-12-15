// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Thrown when a precondition the request sent evaluated to false, such as <c>If-None-Match: *</c> on a create-only
/// write (<see cref="IIfMatchContext.IsCreateOnly"/>) whose resource already exists. The Headless API exception handler
/// answers it with 412 Precondition Failed and the <c>g:precondition_failed</c> error.
/// </summary>
/// <remarks>
/// Throw it only for a precondition the request carried. A conflict the client did not guard with a precondition
/// header, such as a duplicate value on another unique key, is a 409 (<c>ConflictException</c>). The message stays in
/// server logs and never reaches the response.
/// </remarks>
[PublicAPI]
public sealed class PreconditionFailedException : Exception
{
    /// <summary>Initializes a new instance of <see cref="PreconditionFailedException"/> with the default message.</summary>
    public PreconditionFailedException()
        : base(_DefaultMessage) { }

    /// <summary>Initializes a new instance of <see cref="PreconditionFailedException"/> with a custom message.</summary>
    /// <param name="message">A message that describes the precondition that failed.</param>
    public PreconditionFailedException(string message)
        : base(message) { }

    /// <summary>
    /// Initializes a new instance of <see cref="PreconditionFailedException"/> with a custom message and the exception
    /// that caused it.
    /// </summary>
    /// <param name="message">A message that describes the precondition that failed.</param>
    /// <param name="innerException">The exception that caused this exception, or <see langword="null"/>.</param>
    public PreconditionFailedException(string message, Exception? innerException)
        : base(message, innerException) { }

    private const string _DefaultMessage = "A precondition the request sent evaluated to false.";
}
