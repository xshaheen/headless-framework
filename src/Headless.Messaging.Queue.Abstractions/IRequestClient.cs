// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Messaging;

/// <summary>
/// Sends a request on the Queue lane and awaits the one result its responder returns.
/// </summary>
/// <remarks>
/// <para>
/// A request is an ordinary Queue message, so exactly one <see cref="IRespond{TRequest, TResponse}"/> consumer receives
/// it, and it passes through the Queue publish and consume middleware. It is always sent directly: it is never captured
/// in the outbox, delayed, or scheduled. The reply returns only to the calling process.
/// </para>
/// <para>
/// The caller's continuation is at-most-once. When the call fails with <see cref="RequestTimeoutException"/> or
/// <see cref="RequestAbortedException"/>, the responder may still have completed the work. Canceling the call ends only
/// the wait; work the responder already accepted continues.
/// </para>
/// <para>
/// Use <see cref="ConsumeContext.SetResponse{TResponse}(TResponse)"/> callbacks instead when nothing waits for the
/// answer. A call made from inside a transactional inbox unit throws, because waiting there would hold the database
/// transaction for the whole timeout.
/// </para>
/// </remarks>
public interface IRequestClient
{
    /// <summary>Sends <paramref name="request"/> and waits for its response.</summary>
    /// <typeparam name="TRequest">The request message type.</typeparam>
    /// <typeparam name="TResponse">The response type the responder returns.</typeparam>
    /// <param name="topic">The topic of the request. It is a signal, because a request is never stored.</param>
    /// <param name="request">The request payload.</param>
    /// <param name="options">Optional per-call timeout, tenant, correlation, and custom headers.</param>
    /// <param name="cancellationToken">A token that ends the wait. It does not recall a request already sent.</param>
    /// <returns>The responder's response, or the error it returned.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="topic"/> or <paramref name="request"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="request"/> is of a type derived from <typeparamref name="TRequest"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="RequestTimeoutException">No reply arrived before the timeout.</exception>
    /// <exception cref="RequestFaultedException">
    /// The responder threw, or the request never reached one. A returned error is the result, not this exception.
    /// </exception>
    /// <exception cref="ResponseContractMismatchException">
    /// The reply carries a response contract other than the one expected for <typeparamref name="TResponse"/>.
    /// </exception>
    /// <exception cref="RequestNotSentException">
    /// The request never left the caller, or the transport reported the send as failed.
    /// </exception>
    /// <exception cref="RequestAbortedException">The requesting host stopped before the reply arrived.</exception>
    /// <exception cref="Exception">
    /// A <c>MessageDeserializationException</c>: the reply carries the expected response contract, but its body cannot
    /// be read as <typeparamref name="TResponse"/>. It is the one failure outside <see cref="RequestReplyException"/>
    /// besides the caller's own cancellation.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The call runs inside a transactional inbox unit, or <see cref="RequestOptions.Headers"/> contains a reserved
    /// messaging header or control characters.
    /// </exception>
    Task<Result<TResponse>> RequestAsync<TRequest, TResponse>(
        SignalTopic<TRequest> topic,
        TRequest request,
        RequestOptions? options = null,
        CancellationToken cancellationToken = default
    )
        where TRequest : class
        where TResponse : class;

    /// <summary>
    /// Sends <paramref name="request"/> and waits for its reply: the response with the headers its responder set.
    /// </summary>
    /// <remarks>
    /// The call behaves exactly like <see cref="RequestAsync{TRequest, TResponse}"/>, and fails the same ways. Use it when
    /// the caller reads headers the responder set through <see cref="ConsumeContext.SetResponseHeader"/>.
    /// </remarks>
    /// <typeparam name="TRequest">The request message type.</typeparam>
    /// <typeparam name="TResponse">The response type the responder returns.</typeparam>
    /// <param name="topic">The topic of the request. It is a signal, because a request is never stored.</param>
    /// <param name="request">The request payload.</param>
    /// <param name="options">Optional per-call timeout, tenant, correlation, and custom headers.</param>
    /// <param name="cancellationToken">A token that ends the wait. It does not recall a request already sent.</param>
    /// <returns>The reply, or the error the responder returned, which carries no headers.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="topic"/> or <paramref name="request"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="request"/> is of a type derived from <typeparamref name="TRequest"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="RequestTimeoutException">No reply arrived before the timeout.</exception>
    /// <exception cref="RequestFaultedException">
    /// The responder threw, or the request never reached one. A returned error is the result, not this exception.
    /// </exception>
    /// <exception cref="ResponseContractMismatchException">
    /// The reply carries a response contract other than the one expected for <typeparamref name="TResponse"/>.
    /// </exception>
    /// <exception cref="RequestNotSentException">
    /// The request never left the caller, or the transport reported the send as failed.
    /// </exception>
    /// <exception cref="RequestAbortedException">The requesting host stopped before the reply arrived.</exception>
    /// <exception cref="Exception">
    /// A <c>MessageDeserializationException</c>: the reply carries the expected response contract, but its body cannot
    /// be read as <typeparamref name="TResponse"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The call runs inside a transactional inbox unit, or <see cref="RequestOptions.Headers"/> contains a reserved
    /// messaging header or control characters.
    /// </exception>
    Task<Result<Reply<TResponse>>> GetReplyAsync<TRequest, TResponse>(
        SignalTopic<TRequest> topic,
        TRequest request,
        RequestOptions? options = null,
        CancellationToken cancellationToken = default
    )
        where TRequest : class
        where TResponse : class;
}
