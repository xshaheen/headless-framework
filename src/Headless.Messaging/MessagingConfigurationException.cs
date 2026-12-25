// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>Thrown when messaging configuration is invalid at startup.</summary>
/// <param name="message">A description of the configuration error.</param>
/// <param name="innerException">The exception that caused the failure, if any.</param>
[PublicAPI]
public sealed class MessagingConfigurationException(string message, Exception? innerException = null)
    : MessagingException(message, innerException);
