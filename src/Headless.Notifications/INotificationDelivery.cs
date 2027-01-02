// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Messaging;
using Headless.UnitOfWork;

namespace Headless.Notifications;

/// <summary>Carries one committed ledger row from dispatch to <see cref="NotificationSendExecutor"/>.</summary>
internal interface INotificationDelivery
{
    /// <summary>Throws when an autonomous dispatch has nothing to enqueue on, so no ledger row is written first.</summary>
    void ValidateAutonomous();

    /// <summary>
    /// Enqueues the send inside <paramref name="unitOfWork"/>, or durably on its own when it is
    /// <see langword="null"/>.
    /// </summary>
    ValueTask EnqueueAsync(
        NotificationDispatchMessage message,
        string? correlationId,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    );

    /// <summary>Enqueues one delivery failure durably on its own, for the application's handler.</summary>
    ValueTask EnqueueFailureAsync(NotificationFailureMessage message, CancellationToken cancellationToken);
}

/// <summary>Delivers through the Messaging queue lane; chosen by <c>UseMessagingDelivery()</c>.</summary>
internal sealed class MessagingNotificationDelivery(ICommittedQueue? autonomousQueue = null) : INotificationDelivery
{
    public void ValidateAutonomous() => _RequireQueue();

    public async ValueTask EnqueueAsync(
        NotificationDispatchMessage message,
        string? correlationId,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        var messageId = message.SendId.ToString("N");

        if (unitOfWork is not null)
        {
            var outboxOptions = new OutboxOptions
            {
                MessageId = messageId,
                CorrelationId = correlationId,
                TenantId = message.TenantId,
            };

            await unitOfWork
                .Outbox.EnqueueAsync(NotificationTopics.Dispatch, message, outboxOptions, cancellationToken)
                .ConfigureAwait(false);

            return;
        }

        await _RequireQueue()
            .EnqueueAsync(
                NotificationTopics.Dispatch,
                message,
                new QueueOptions
                {
                    MessageId = messageId,
                    CorrelationId = correlationId,
                    TenantId = message.TenantId,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // No message id of its own: a failure queued again after a crash must not be dropped as a duplicate of a message
    // that may never have been stored.
    public async ValueTask EnqueueFailureAsync(NotificationFailureMessage message, CancellationToken cancellationToken)
    {
        var tenantId = NotificationFailureTenant.Of(message.Failure);

        await _RequireQueue()
            .EnqueueAsync(
                NotificationTopics.DeliveryFailure,
                message,
                new QueueOptions
                {
                    TenantId = tenantId,
                    // A host-scope failure has no tenant on purpose, which RequireTenantOnPublish refuses otherwise.
                    IsSystemMessage = tenantId is null,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private ICommittedQueue _RequireQueue() =>
        autonomousQueue
        ?? throw new InvalidOperationException(
            "Notifications deliver through Messaging, but Headless Messaging is not registered. Call "
                + "AddHeadlessMessaging during startup, or choose UseJobsDelivery()."
        );
}

/// <summary>Delivers through a one-shot Headless job; chosen by <c>UseJobsDelivery()</c>.</summary>
internal sealed class JobsNotificationDelivery(
    IJobScheduler? autonomousScheduler = null,
    SchedulerOptionsBuilder? schedulerOptions = null
) : INotificationDelivery
{
    public void ValidateAutonomous() => _RequireScheduler();

    public async ValueTask EnqueueAsync(
        NotificationDispatchMessage message,
        string? correlationId,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        var options = new JobOptions
        {
            CorrelationId = correlationId,
            TenantId = message.TenantId,
            // The ledger row is already committed, so an app-wide lateness default must not drop its only delivery.
            DisableMaxLateness = true,
        };

        if (message.TenantId is null)
        {
            // A host-scope send has no tenant on purpose, which RequireTenantOnEnqueue refuses unless the job says so.
            // A system job captures no ambient culture, so capture it here the way an ordinary job would: a send without
            // a recorded locale renders in it.
            _ = CultureHelper.TryResolveTags(
                explicitCulture: null,
                explicitUICulture: null,
                captureAmbient: schedulerOptions?.PropagateCulture ?? true,
                JobContract.CultureMaxLength,
                out var culture,
                out var uiCulture,
                out _,
                out _
            );
            options = options with
            {
                IsSystemJob = true,
                // Jobs applies a culture given alone to the UI culture too, which would then hide DefaultLocale.
                Culture = uiCulture is null ? null : culture,
                UICulture = uiCulture,
            };
        }

        if (unitOfWork is not null)
        {
            await unitOfWork.Jobs.EnqueueAsync(message, options, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _RequireScheduler().EnqueueAsync(message, options, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask EnqueueFailureAsync(NotificationFailureMessage message, CancellationToken cancellationToken)
    {
        var tenantId = NotificationFailureTenant.Of(message.Failure);

        await _RequireScheduler()
            .EnqueueAsync(
                message,
                new JobOptions
                {
                    TenantId = tenantId,
                    // A host-scope failure has no tenant on purpose, which RequireTenantOnEnqueue refuses otherwise.
                    IsSystemJob = tenantId is null,
                    // The ledger forgets the failure once it is queued, so lateness must not drop it.
                    DisableMaxLateness = true,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private IJobScheduler _RequireScheduler() =>
        autonomousScheduler
        ?? throw new InvalidOperationException(
            "Notifications deliver through Jobs, but no Headless IJobScheduler is registered. Call AddHeadlessJobs "
                + "during startup, or choose UseMessagingDelivery()."
        );
}
