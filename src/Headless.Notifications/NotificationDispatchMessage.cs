// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Reliability;

namespace Headless.Notifications;

/// <summary>
/// Durable work item that points one queued delivery at its send-ledger row. It holds identifiers only: everything
/// else is read from the ledger or resolved by the application at send time.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record NotificationDispatchMessage
{
    /// <summary>The durable Messaging contract name for this message.</summary>
    public const string MessageName = "headless.notifications.dispatch";

    /// <summary>Gets the send-ledger row identifier.</summary>
    public required Guid SendId { get; init; }

    /// <summary>Gets the tenant identifier, or <see langword="null"/> for host scope.</summary>
    public string? TenantId { get; init; }
}

/// <summary>
/// Internal signal thrown by <see cref="NotificationSendExecutor"/> only after the ledger row was safely released as
/// <see cref="NotificationSendStatus.Retrying"/>, instructing the delivery's failure policy to retry.
/// </summary>
internal sealed class NotificationRetryableSendException(
    Guid sendId,
    string channel,
    string? failureKind,
    TimeSpan? retryAfter
)
    : InvalidOperationException(
        $"Notification send '{sendId}' on channel '{channel}' failed with retryable kind '{failureKind ?? "Transient"}'."
    ),
        IHasRetryAfter
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Internal signal thrown by <see cref="NotificationSendExecutor"/> when the ledger could not be asked for the send, or
/// the send could not be queued for its due time. No provider call was made, and ending the delivery here would strand
/// the send until the abandonment sweep fails it.
/// </summary>
internal sealed class NotificationSendNotStartedException(Guid sendId, string step, Exception innerException)
    : InvalidOperationException(
        $"Notification send '{sendId}' did not start: {step} failed. The delivery tries again.",
        innerException
    );

/// <summary>
/// Failure policy shared by the Messaging consumer and the job that deliver a send: retries only explicit pre-send
/// retryable outcomes, attempts that never started, or pre-send cancellations
/// (<see cref="OperationCanceledException"/>) and never blindly retries unknown or terminal errors. The delayed retry
/// budget covers the maximum validated <see cref="NotificationsOptions.MaxAttempts"/> (20) so the executor's attempt
/// cap is always the binding limit.
/// </summary>
public sealed class NotificationDispatchFailurePolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy
            .Immediate(retries: 1)
            .Delayed(retries: 19, initialDelay: TimeSpan.FromSeconds(30), maxDelay: TimeSpan.FromMinutes(15))
            .FailWhen(static ex =>
                ex
                    is not (
                        NotificationRetryableSendException
                        or NotificationSendNotStartedException
                        or OperationCanceledException
                    )
            );
}

/// <summary>Executes each send delivered through the Messaging queue lane.</summary>
[QueueConsumer(Identity, FailurePolicy = typeof(NotificationDispatchFailurePolicy))]
internal sealed class NotificationDispatchConsumer(NotificationSendExecutor executor)
    : IConsume<NotificationDispatchMessage>
{
    /// <summary>The durable consumer identity that <c>Tune</c> refers to.</summary>
    public const string Identity = "headless.notifications.dispatch";

    public async ValueTask<Result> HandleAsync(
        ConsumeContext<NotificationDispatchMessage> context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);

        await executor.ExecuteAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return Result.Success;
    }
}

/// <summary>Executes each send delivered through Jobs.</summary>
/// <remarks>
/// A job whose host died runs again, which is safe: the ledger refuses a second claim of a send that may have
/// reached a provider, and the abandonment sweep settles it as <see cref="NotificationSendStatus.Unknown"/>.
/// </remarks>
[Job(Identity, FailurePolicy = typeof(NotificationDispatchFailurePolicy))]
internal sealed class NotificationDispatchJob(NotificationSendExecutor executor) : IJob<NotificationDispatchMessage>
{
    /// <summary>The durable Jobs identity that <c>Tune</c> and configuration refer to.</summary>
    public const string Identity = "headless.notifications.dispatch";

    public async ValueTask<Result> HandleAsync(
        JobContext<NotificationDispatchMessage> context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);

        await executor.ExecuteAsync(context.Request, context.CorrelationId, cancellationToken).ConfigureAwait(false);

        return Result.Success;
    }
}
