// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.RequestReply;

/// <summary>
/// Fails a request that succeeded without a response, such as one whose error a middleware replaced with a success. A
/// caller is promised a response or a typed failure, so the attempt ends terminally and the caller gets a <see cref="RequestFaultCodes.NullResponse"/> fault.
/// </summary>
#pragma warning disable CA1064 // Deliberately internal: the executor maps it to a fault code; no caller catches it.
internal sealed class ResponderNullResponseException(Type responderType)
    : Exception(
        $"Responder {responderType.FullName ?? responderType.Name} ended without a response; a request needs one."
    );
#pragma warning restore CA1064
