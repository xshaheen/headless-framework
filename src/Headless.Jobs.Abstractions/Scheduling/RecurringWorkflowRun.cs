// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// One firing of a recurring workflow definition, built and ready to insert: a new instance, its job tree, its hidden
/// completion row, and its compensation descriptors. A provider writes it, with the occurrence that records the firing,
/// in the same transaction that decides the firing is due and not overlapping.
/// </summary>
/// <remarks>
/// The rows carry everything <see cref="IJobPersistenceProvider.AddWorkflowAsync"/> takes and are written the same way,
/// including the store-clock resolution of relative due times through <see cref="Seeder"/> and of
/// <see cref="DeadlineDuration"/>.
/// </remarks>
public sealed record RecurringWorkflowRun
{
    /// <summary>The workflow instance row, with <see cref="JobWorkflowInstanceEntity.CronJobId"/> set.</summary>
    public required JobWorkflowInstanceEntity Instance { get; init; }

    /// <summary>The root job with its child tree attached and <c>WorkflowId</c> stamped.</summary>
    public required TimeJobEntity Root { get; init; }

    /// <summary>The hidden completion row of the workflow.</summary>
    public required TimeJobEntity CompletionJob { get; init; }

    /// <summary>The unarmed compensation descriptors the workflow's steps declare.</summary>
    public required IReadOnlyList<JobCompensationDescriptorEntity> CompensationDescriptors { get; init; }

    /// <summary>The workflow deadline counted from the store write, or <see langword="null"/> for none.</summary>
    public TimeSpan? DeadlineDuration { get; init; }

    /// <summary>Resolves the due times the store owns, or <see langword="null"/> when every row carries one.</summary>
    public TimeJobDueTimeSeeder? Seeder { get; init; }

    // The receipt records a firing that already happened; no node ever claims it.
    internal void MarkReceipt(CronJobOccurrenceEntity occurrence, DateTimeOffset at)
    {
        occurrence.Status = JobStatus.Succeeded;
        occurrence.ExecutedAt = at;
        occurrence.UpdatedAt = at;
        occurrence.CorrelationId = Root.CorrelationId;
        occurrence.IsWorkflowOccurrence = true;
        occurrence.WorkflowInstanceId = Instance.Id;
    }

    // A definition cannot gain or lose a workflow without a new schedule revision, which the fence already checked.
    internal static void EnsureMatches(CronJobEntity definition, RecurringWorkflowRun? workflow)
    {
        if ((definition.WorkflowTemplate is not null) != (workflow is not null))
        {
            throw new InvalidOperationException(
                $"Cron definition '{definition.Id}' and the request disagree on whether it starts a workflow."
            );
        }
    }
}
