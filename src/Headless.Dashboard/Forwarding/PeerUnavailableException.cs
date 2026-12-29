// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Dashboard;

/// <summary>
/// A peer did not answer a forwarded call, refused this node, answered an error status, or sent an answer this node
/// could not read.
/// </summary>
internal sealed class PeerUnavailableException(string message, PeerState peerState, bool isPreMutationRefusal)
    : InvalidOperationException(message)
{
    public PeerState PeerState { get; } = peerState;

    public bool IsPreMutationRefusal { get; } = isPreMutationRefusal;
}

internal static class PeerUnavailableResults
{
    /// <summary>
    /// Answers a forwarded peer failure as <c>502</c> with the exception's message as <c>detail</c>, and sets
    /// <see cref="ForwardingProtocol.NodeStateHeader"/> when the peer did not answer.
    /// </summary>
    public static IResult ToProblem(PeerUnavailableException exception, HttpContext context)
    {
        if (exception.PeerState != PeerState.Answering)
        {
            context.Response.Headers[ForwardingProtocol.NodeStateHeader] = exception.PeerState.ToWire();
        }

        return TypedResults.Problem(detail: exception.Message, statusCode: StatusCodes.Status502BadGateway);
    }
}
