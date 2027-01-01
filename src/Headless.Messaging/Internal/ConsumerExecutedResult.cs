// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Messaging.Internal;

internal sealed class ConsumerExecutedResult(
    object? result,
    MessageTypeHandle? resultMessageType,
    string msgId,
    string? callbackName,
    IDictionary<string, string?>? callbackHeader,
    string? responseCallbackName = null
)
{
    public object? Result { get; init; } = result;

    /// <summary>The declared type of <see cref="Result"/>, which the callback publish names as its contract.</summary>
    public MessageTypeHandle? ResultMessageType { get; init; } = resultMessageType;

    public Type? ResultType => ResultMessageType?.Type;

    public string MessageId { get; init; } = msgId;

    /// <summary>The message name the captured response is published to (the current message's callback destination).</summary>
    public string? CallbackName { get; init; } = callbackName;

    public IDictionary<string, string?>? CallbackHeader { get; set; } = callbackHeader;

    /// <summary>
    /// The callback name to stamp on the published response so the next hop in a callback chain can
    /// react to it. Captured from <c>ConsumeContext.SetResponseCallbackName</c>; maps to
    /// <c>PublishOptions.CallbackName</c> on the response publish.
    /// </summary>
    public string? ResponseCallbackName { get; init; } = responseCallbackName;

    /// <summary>
    /// The error the consumer, or a middleware around it, returned. The caller fails the attempt with it; no callback or
    /// reply leaves for one.
    /// </summary>
    public Error? Error { get; init; }

    /// <summary>The value a responder returned for the request's caller.</summary>
    public object? Reply { get; init; }

    /// <summary>The responder's declared response type, which names the reply's contract.</summary>
    public Type? ReplyType { get; init; }
}
