// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Emails;

/// <summary>
/// Defines the optional batch-sending capability: delivering a batch of distinct email messages in one
/// provider operation or amortized transport session.
/// </summary>
/// <remarks>
/// Resolve <see cref="IBatchEmailSender"/> from dependency injection directly (or as a keyed service for a named
/// sender), or check <c>sender is IBatchEmailSender</c> on an <see cref="IEmailSender"/>. Providers without native
/// batch support (AWS SES, whose bulk API is template-only, and Azure Communication Services) do not implement or
/// register this interface; callers that need to send many emails over such a provider should loop
/// <see cref="IEmailSender.SendAsync"/>.
/// </remarks>
[PublicAPI]
public interface IBatchEmailSender
{
    /// <summary>Sends every email message in <paramref name="request"/> and returns per-email outcomes in request order.</summary>
    /// <param name="request">The batch of email messages and batch-level options to send.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="SendBatchEmailResponse"/> carrying one <see cref="SendSingleEmailResponse"/> per email in
    /// <see cref="SendBatchEmailRequest.Emails"/>, in the same order. As with <see cref="IEmailSender"/>, provider
    /// and transport failures are returned rather than thrown.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="request"/>, <see cref="SendBatchEmailRequest.Emails"/>, or any entry in
    /// <see cref="SendBatchEmailRequest.Emails"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <see cref="SendBatchEmailRequest.Emails"/> is empty, <see cref="SendBatchEmailRequest.ValidationMode"/> is not
    /// a defined enum value, or any email or idempotency key fails validation.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// An email in <see cref="SendBatchEmailRequest.Emails"/> has neither an HTML nor a text body.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// The operation was canceled through <paramref name="cancellationToken"/>.
    /// </exception>
    ValueTask<SendBatchEmailResponse> SendBatchAsync(
        SendBatchEmailRequest request,
        CancellationToken cancellationToken = default
    );
}
