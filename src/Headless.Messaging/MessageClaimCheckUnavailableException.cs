// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// A claimed message body this host cannot read now: no claim check is registered, or the body is in a store this host
/// is not configured to read.
/// </summary>
/// <remarks>
/// It is a configuration fault, not a lost body, so it goes to the consumer's failure policy like any other failure. A
/// rolling deploy that reaches publishers before consumers therefore retries the message instead of losing it.
/// </remarks>
[PublicAPI]
public sealed class MessageClaimCheckUnavailableException(string message, Exception? innerException = null)
    : MessagingException(message, innerException);
