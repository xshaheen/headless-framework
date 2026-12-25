// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>Thrown, or returned in an <c>OperateResult</c>, when the broker did not take a message.</summary>
/// <param name="message">A description of the failure, for the log.</param>
/// <param name="innerException">The broker client's exception, if any.</param>
[PublicAPI]
public sealed class MessageSendFailedException(string message, Exception? innerException = null)
    : MessagingException(message, innerException);
