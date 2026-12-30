// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.Managers;

internal sealed partial class InternalJobsManager
{
    /// <summary>
    /// Builds the workflow a due definition starts, or <see langword="null"/> when the definition changed since the
    /// candidate was read or this node cannot read its template. Nothing is written for a <see langword="null"/>.
    /// </summary>
    private async Task<RecurringWorkflowRun?> _BuildRecurringWorkflowAsync(
        CronDispatchCandidate candidate,
        DateTimeOffset rootDueAt,
        CancellationToken cancellationToken
    )
    {
        var definition = await persistenceProvider
            .GetCronJobByIdAsync(candidate.CronJobId, cancellationToken)
            .ConfigureAwait(false);

        if (definition?.WorkflowTemplate is not { } bytes || definition.ScheduleRevision != candidate.ScheduleRevision)
        {
            return null;
        }

        RecurringWorkflowTemplate template;

        try
        {
            template = RecurringWorkflowTemplate.Deserialize(bytes);
        }
        catch (JsonException exception)
        {
            // A newer node wrote a format this one does not know. Leave the firing to a node that can read it, and stop
            // selecting it here: it stays due, so this node would otherwise wake for it again without a pause.
            if (_nodeLocalSuppressions.Suppress(candidate.CronJobId, candidate.ScheduleRevision))
            {
                logger.RecurringWorkflowTemplateUnreadable(exception, candidate.CronJobId, candidate.FunctionName);
            }

            return null;
        }

        using var activity = JobsDiagnostics.StartSchedule(JobType.TimeJob, definition.Function);

        return JobsManager.AssembleRecurringWorkflow(
            definition,
            template,
            rootDueAt,
            timeProvider.GetUtcNow(),
            JobTraceParent.Capture(activity),
            guidGenerator,
            schedulerOptions.WorkflowRetentionSeconds
        );
    }

    // Runs after the write committed: the steps are ordinary time jobs, so only the wait has to end and the views hear.
    private async Task _SignalRecurringWorkflowStartedAsync(Guid workflowId, DateTimeOffset dueAt)
    {
        _WakeSchedulerFor(dueAt);

        await _NotifyBestEffortAsync(() => notificationHubSender.WorkflowChangedNotifyAsync(workflowId), workflowId)
            .ConfigureAwait(false);
    }
}

internal static partial class InternalJobsManagerRecurringWorkflowLog
{
    [LoggerMessage(
        EventId = 3290,
        Level = LogLevel.Error,
        Message = "Cannot read the workflow template of recurring definition {CronJobId} ({Function}); it was not started on this node."
    )]
    public static partial void RecurringWorkflowTemplateUnreadable(
        this ILogger logger,
        Exception exception,
        Guid cronJobId,
        string function
    );
}
