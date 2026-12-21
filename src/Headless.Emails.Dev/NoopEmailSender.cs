// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Emails.Dev;

/// <summary>
/// Discards every email message without sending network requests or saving content.
/// </summary>
/// <remarks>
/// Useful in test environments or behind feature flags where email sending must be disabled without
/// changing application code. No I/O or network calls are made.
/// </remarks>
internal sealed class NoopEmailSender : IEmailSender, IBatchEmailSender
{
    /// <summary>
    /// Discards the email message and returns a successful response.
    /// </summary>
    /// <param name="request">Ignored.</param>
    /// <param name="cancellationToken">Ignored.</param>
    /// <returns>Always a successful <see cref="SendSingleEmailResponse"/> instance.</returns>
    public ValueTask<SendSingleEmailResponse> SendAsync(
        SendSingleEmailRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return ValueTask.FromResult(SendSingleEmailResponse.Succeeded());
    }

    /// <summary>
    /// Discards every email message in the batch and returns a successful aggregate response.
    /// </summary>
    /// <param name="request">The batch request whose item count determines the response length.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A batch response where every entry succeeded.</returns>
    public ValueTask<SendBatchEmailResponse> SendBatchAsync(
        SendBatchEmailRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Emails);
        Argument.IsNotEmpty(request.Emails);
        cancellationToken.ThrowIfCancellationRequested();

        return ValueTask.FromResult(
            SendBatchEmailResponse.FromAggregate(request.Emails.Count, SendSingleEmailResponse.Succeeded())
        );
    }
}
