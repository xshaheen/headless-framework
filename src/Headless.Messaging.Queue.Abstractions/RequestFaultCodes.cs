// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Stable codes a fault reply carries, exposed on <see cref="RequestFaultedException.Code"/>. The values are wire
/// contract and never change.
/// </summary>
public static class RequestFaultCodes
{
    /// <summary>
    /// The responder threw, and no retry before the request's deadline succeeded. An error it returned is the result of the
    /// call instead.
    /// </summary>
    public const string HandlerFailed = "handler_failed";

    /// <summary>
    /// The request reached a consumer that does not respond to requests. The responder host committed and skipped it,
    /// so no work ran.
    /// </summary>
    public const string NoResponder = "no_responder";

    /// <summary>
    /// The responder host rejected the request on arrival, for example because its contract version did not match or
    /// its body could not be deserialized. No work ran.
    /// </summary>
    public const string RequestRejected = "request_rejected";

    /// <summary>
    /// The responder ended without a response, for example because a consume middleware replaced its error with a success.
    /// </summary>
    public const string NullResponse = "null_response";

    /// <summary>
    /// The responder completed the work, but its response could not be built or sent, for example because the
    /// serializer failed or the broker refused a reply that large. The work's effects stand.
    /// </summary>
    public const string ResponseNotSent = "response_not_sent";
}
