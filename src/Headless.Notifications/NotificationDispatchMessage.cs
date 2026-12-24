// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Headless.Messaging;
using Headless.Reliability;

namespace Headless.Notifications;

/// <summary>
/// Durable queue message carrying one allowed <c>(event, channel, recipient)</c> delivery from dispatch to the
/// notification send consumer.
/// </summary>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record NotificationDispatchMessage
{
    /// <summary>The durable Messaging contract name for this message.</summary>
    public const string MessageName = "headless.notifications.dispatch";

    /// <summary>Gets the send-ledger row identifier committed before this message was enqueued.</summary>
    public required Guid SendId { get; init; }

    /// <summary>Gets the tenant identifier, or <see langword="null"/> for host scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets the logical notification event identifier.</summary>
    public required string EventId { get; init; }

    /// <summary>Gets the notification type identifier.</summary>
    public required string NotificationType { get; init; }

    /// <summary>Gets the template code rendered at send time.</summary>
    public required string TemplateCode { get; init; }

    /// <summary>Gets the target channel identifier.</summary>
    public required string Channel { get; init; }

    /// <summary>Gets the target recipient.</summary>
    public required NotificationRecipient Recipient { get; init; }

    /// <summary>
    /// Gets the resolved BCP-47 locale tag from notification override, recipient preference, or
    /// <c>IRecipientLocaleResolver</c>, or <see langword="null"/> to inherit ambient or default culture.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>Gets the optional JSON-serialized template parameters.</summary>
    public string? ParametersJson { get; init; }

    /// <summary>Gets the opaque delivery-status callback token, when generated.</summary>
    public string? CallbackToken { get; init; }

    /// <summary>Gets an optional named sender override chosen by the channel policy.</summary>
    public string? SenderName { get; init; }

    /// <summary>Gets optional request metadata.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>
/// Internal signal thrown by <see cref="NotificationDispatchConsumer"/> only after the ledger row was safely
/// released as <see cref="NotificationSendStatus.Retrying"/>, instructing Messaging's failure policy to retry.
/// </summary>
internal sealed class NotificationRetryableSendException(Guid sendId, string channel, string? failureKind)
    : InvalidOperationException(
        $"Notification send '{sendId}' on channel '{channel}' failed with retryable kind '{failureKind ?? "Transient"}'."
    );

/// <summary>
/// Failure policy for <see cref="NotificationDispatchConsumer"/>: retries only explicit pre-send retryable outcomes
/// (<see cref="NotificationRetryableSendException"/>) or pre-send cancellations (<see cref="OperationCanceledException"/>)
/// and never blindly retries unknown or terminal errors. The delayed retry budget covers the maximum validated
/// <see cref="NotificationsOptions.MaxAttempts"/> (20) so the executor's attempt cap is always the binding limit.
/// </summary>
[PublicAPI]
public sealed class NotificationDispatchFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy
            .Immediate(retries: 1)
            .Delayed(retries: 19, initialDelay: TimeSpan.FromSeconds(30), maxDelay: TimeSpan.FromMinutes(15))
            .FailWhen(static ex => ex is not (NotificationRetryableSendException or OperationCanceledException));
}

/// <summary>
/// Consumes <see cref="NotificationDispatchMessage"/> items from the Messaging queue lane and executes each send
/// through <see cref="NotificationSendExecutor"/>.
/// </summary>
[QueueConsumer(Identity, FailurePolicy = typeof(NotificationDispatchFailurePolicy))]
internal sealed class NotificationDispatchConsumer(NotificationSendExecutor executor)
    : IConsume<NotificationDispatchMessage>
{
    /// <summary>The durable consumer identity that <c>Tune</c> refers to.</summary>
    public const string Identity = "headless.notifications.dispatch";

    public ValueTask ConsumeAsync(
        ConsumeContext<NotificationDispatchMessage> context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);

        return executor.ExecuteAsync(context.Message, cancellationToken);
    }
}
