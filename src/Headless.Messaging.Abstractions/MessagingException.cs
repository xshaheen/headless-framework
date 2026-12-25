// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// The base of the exceptions that publishing, consuming, and request/reply raise, so an application can catch or log a
/// messaging failure without naming each type.
/// </summary>
/// <remarks>
/// A handler's own exception never derives from it: it reaches the failure policy as thrown. Nor does an argument error
/// or a cancellation, which keep their .NET types.
/// </remarks>
/// <param name="message">A description of the failure, for the log.</param>
/// <param name="innerException">The exception that caused the failure, if any.</param>
[PublicAPI]
public abstract class MessagingException(string message, Exception? innerException = null)
    : Exception(message, innerException);
