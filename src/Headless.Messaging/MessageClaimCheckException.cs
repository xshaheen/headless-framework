// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// A claimed message body that can never be read correctly: it is missing, its length or SHA-256 differs from the
/// claim-check header, the header is malformed, or the location does not belong to the message.
/// </summary>
/// <remarks>
/// No retry can fix it, so the message ends <c>Failed</c> with the failure fingerprint
/// <see cref="MessagingFailureFingerprints.ClaimCheckMissing"/> and spends no retry budget.
/// </remarks>
[PublicAPI]
public sealed class MessageClaimCheckException(string message, Exception? innerException = null)
    : MessagingException(message, innerException);
