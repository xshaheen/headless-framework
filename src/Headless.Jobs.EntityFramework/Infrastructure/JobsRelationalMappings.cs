// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

#pragma warning disable MA0048 // A topic file: its types are peers with no main type, so the file is named for the topic.
// Only the columns the native claim strategies actually name in raw SQL belong here. The schedule-position columns
// are deliberately absent, because the advance goes through EF's ExecuteUpdate. Add one when native SQL needs it.
internal sealed record CronDefinitionRelationalMapping(
    string Table,
    string Id,
    string IsPaused,
    string ScheduleRevision,
    string Function
)
{
    public static CronDefinitionRelationalMapping Create<TDbContext, TCronJob>(TDbContext dbContext)
        where TDbContext : DbContext
        where TCronJob : CronJobEntity
    {
        return JobsEntityTable.For<TCronJob>(dbContext).Map(_Create);
    }

    private static CronDefinitionRelationalMapping _Create(JobsEntityTable table)
    {
        return new CronDefinitionRelationalMapping(
            table.Name,
            table.Column(nameof(CronJobEntity.Id)),
            table.Column(nameof(CronJobEntity.IsPaused)),
            table.Column(nameof(CronJobEntity.ScheduleRevision)),
            table.Column(nameof(CronJobEntity.Function))
        );
    }
}

internal sealed record CronOccurrenceRelationalMapping(
    string Table,
    string Id,
    string Status,
    string ExecutionTime,
    string CronJobId,
    JobsLeaseColumns Lease,
    string OnNodeDeath,
    string ElapsedTime,
    string RetryCount,
    string CreatedAt,
    string UpdatedAt,
    string RecoveredFromUtc,
    string Disposition,
    string Function,
    string ContractVersion,
    string Request,
    string CorrelationId,
    string CausationId,
    string Culture,
    string UICulture,
    string ChangedAt
)
{
    /// <summary>
    /// The occupied-instant accounting rule as a SQL predicate over one occurrence row, in the SAME shape the
    /// LINQ providers use via <see cref="CronOccurrenceAccounting.InstantViewSelector{TCronJob}" />: a row accounts
    /// for its instant unless it is the one status/disposition pair that owes another fire. The status and
    /// disposition literals are read off <see cref="CronOccurrenceAccounting" /> rather than spelled here, so the
    /// natives cannot drift from the rule.
    /// </summary>
    /// <param name="statusParameter">Placeholder bound to the unaccounted status name.</param>
    /// <param name="dispositionParameter">Placeholder bound to the unaccounted disposition name.</param>
    public string AccountsForInstantPredicate(string statusParameter, string dispositionParameter)
    {
        return $"NOT ({Status} = {statusParameter} AND {Disposition} = {dispositionParameter})";
    }

    /// <summary>The status literal an unaccounted row carries, for binding to the accounting predicate.</summary>
    public static string UnaccountedStatusValue => CronOccurrenceAccounting.UnaccountedStatus.ToString();

    /// <summary>The disposition literal an unaccounted row carries, for binding to the accounting predicate.</summary>
    public static string UnaccountedDispositionValue => CronOccurrenceAccounting.UnaccountedDisposition.ToString();

    public static CronOccurrenceRelationalMapping Create<TDbContext, TCronJob>(TDbContext dbContext)
        where TDbContext : DbContext
        where TCronJob : CronJobEntity
    {
        return JobsEntityTable.For<CronJobOccurrenceEntity<TCronJob>>(dbContext).Map(_Create);
    }

    private static CronOccurrenceRelationalMapping _Create(JobsEntityTable table)
    {
        return new CronOccurrenceRelationalMapping(
            table.Name,
            table.Column(nameof(CronJobOccurrenceEntity<>.Id)),
            table.Column(nameof(CronJobOccurrenceEntity<>.Status)),
            table.Column(nameof(CronJobOccurrenceEntity<>.ExecutionTime)),
            table.Column(nameof(CronJobOccurrenceEntity<>.CronJobId)),
            JobsLeaseColumns.For(table),
            table.Column(nameof(CronJobOccurrenceEntity<>.OnNodeDeath)),
            table.Column(nameof(CronJobOccurrenceEntity<>.ElapsedTime)),
            table.Column(nameof(CronJobOccurrenceEntity<>.RetryCount)),
            table.Column(nameof(CronJobOccurrenceEntity<>.CreatedAt)),
            table.Column(nameof(CronJobOccurrenceEntity<>.UpdatedAt)),
            // The native claim RETURNs/OUTPUTs this so a claimed row carries its recovery stamp out of the store
            // rather than trusting the caller to have supplied it.
            table.Column(nameof(CronJobOccurrenceEntity<>.RecoveredFromUtc)),
            table.Column(nameof(CronJobOccurrenceEntity<>.Disposition)),
            table.Column(nameof(CronJobOccurrenceEntity<>.Function)),
            table.Column(nameof(CronJobOccurrenceEntity<>.ContractVersion)),
            table.Column(nameof(CronJobOccurrenceEntity<>.Request)),
            table.Column(nameof(CronJobOccurrenceEntity<>.CorrelationId)),
            table.Column(nameof(CronJobOccurrenceEntity<>.CausationId)),
            table.Column(nameof(CronJobOccurrenceEntity<>.Culture)),
            table.Column(nameof(CronJobOccurrenceEntity<>.UICulture)),
            // Every native claim stamps the change marker beside the claim, so a change read on any node sees it.
            table.Column(nameof(CronJobOccurrenceEntity<>.ChangedAt))
        );
    }
}

internal sealed record TimeJobRelationalMapping(
    string Table,
    string Id,
    string? IdIndex,
    string? ClaimableIndex,
    string Status,
    JobsLeaseColumns Lease,
    string OnNodeDeath,
    string UpdatedAt,
    string ExecutionTime,
    string AuthoredExecutionTime,
    string ParentId,
    string? ParentIdIndex,
    string RunCondition,
    string DecisionPath,
    string SelectedDecisionPath,
    string Function,
    string ChangedAt,
    string JoinId,
    string JoinPolicy,
    string? JoinIdIndex,
    string WorkflowId,
    string? WorkflowIdIndex,
    string CancelRequested,
    string CancelRequestedAt,
    string EligibleAt,
    string IncompatibleBackoffUntil,
    string AttemptStartedAt,
    string CompensationForStepId,
    string CompensationAttemptTimeoutTicks,
    string RetryCount,
    string SkippedReason,
    string FailureFingerprint,
    string WaitArmedAt
)
{
    public static TimeJobRelationalMapping Create<TDbContext, TTimeJob>(TDbContext dbContext)
        where TDbContext : DbContext
        where TTimeJob : TimeJobEntity<TTimeJob>
    {
        return JobsEntityTable.For<TTimeJob>(dbContext).Map(_Create);
    }

    private static TimeJobRelationalMapping _Create(JobsEntityTable table)
    {
        var statusColumn = table.Column(nameof(TimeJobEntity.Status));
        return new TimeJobRelationalMapping(
            table.Name,
            table.Column(nameof(TimeJobEntity.Id)),
            table.KeyIndex,
            // The filtered claimable index over Idle and Queued rows, absent when the model omits it.
            table.CompositeIndex(
                [nameof(TimeJobEntity.ExecutionTime), nameof(TimeJobEntity.Id)],
                $"{statusColumn} IN ('{nameof(JobStatus.Idle)}', '{nameof(JobStatus.Queued)}')"
            ),
            statusColumn,
            JobsLeaseColumns.For(table),
            table.Column(nameof(TimeJobEntity.OnNodeDeath)),
            table.Column(nameof(TimeJobEntity.UpdatedAt)),
            table.Column(nameof(TimeJobEntity.ExecutionTime)),
            table.Column(nameof(TimeJobEntity.AuthoredExecutionTime)),
            table.Column(nameof(TimeJobEntity.ParentId)),
            table.Index(nameof(TimeJobEntity.ParentId)),
            table.Column(nameof(TimeJobEntity.RunCondition)),
            table.Column(nameof(TimeJobEntity.DecisionPath)),
            table.Column(nameof(TimeJobEntity.SelectedDecisionPath)),
            table.Column(nameof(TimeJobEntity.Function)),
            table.Column(nameof(TimeJobEntity.ChangedAt)),
            table.Column(nameof(TimeJobEntity.JoinId)),
            table.Column(nameof(TimeJobEntity.JoinPolicy)),
            table.Index(nameof(TimeJobEntity.JoinId)),
            table.Column(nameof(TimeJobEntity.WorkflowId)),
            table.Index(nameof(TimeJobEntity.WorkflowId)),
            table.Column(nameof(TimeJobEntity.CancelRequested)),
            table.Column(nameof(TimeJobEntity.CancelRequestedAt)),
            table.Column(nameof(TimeJobEntity.EligibleAt)),
            table.Column(nameof(TimeJobEntity.IncompatibleBackoffUntil)),
            table.Column(nameof(TimeJobEntity.AttemptStartedAt)),
            table.Column(nameof(TimeJobEntity.CompensationForStepId)),
            table.Column(nameof(TimeJobEntity.CompensationAttemptTimeoutTicks)),
            table.Column(nameof(TimeJobEntity.RetryCount)),
            table.Column(nameof(TimeJobEntity.SkippedReason)),
            table.Column(nameof(TimeJobEntity.FailureFingerprint)),
            table.Column(nameof(TimeJobEntity.WaitArmedAt))
        );
    }
}

/// <summary>The delimited table and columns of <see cref="JobWorkflowInstanceEntity"/>.</summary>
internal sealed record WorkflowInstanceRelationalMapping(
    string Table,
    string Id,
    string Name,
    string RootFunction,
    string Status,
    string TenantId,
    string CorrelationId,
    string Revision,
    string EndReason,
    string DeadlineAt,
    string CurrentCompensationRound,
    string RetentionSeconds,
    string PurgeAfter,
    string CreatedAt,
    string CompletedAt,
    string ChangedAt,
    string? DeadlineAtIndex
)
{
    public static WorkflowInstanceRelationalMapping? TryCreate(DbContext dbContext)
    {
        return JobsEntityTable.TryFor<JobWorkflowInstanceEntity>(dbContext)?.Map(_Create);
    }

    public static WorkflowInstanceRelationalMapping Create(DbContext dbContext)
    {
        return JobsEntityTable.For<JobWorkflowInstanceEntity>(dbContext).Map(_Create);
    }

    private static WorkflowInstanceRelationalMapping _Create(JobsEntityTable table)
    {
        return new WorkflowInstanceRelationalMapping(
            table.Name,
            table.Column(nameof(JobWorkflowInstanceEntity.Id)),
            table.Column(nameof(JobWorkflowInstanceEntity.Name)),
            table.Column(nameof(JobWorkflowInstanceEntity.RootFunction)),
            table.Column(nameof(JobWorkflowInstanceEntity.Status)),
            table.Column(nameof(JobWorkflowInstanceEntity.TenantId)),
            table.Column(nameof(JobWorkflowInstanceEntity.CorrelationId)),
            table.Column(nameof(JobWorkflowInstanceEntity.Revision)),
            table.Column(nameof(JobWorkflowInstanceEntity.EndReason)),
            table.Column(nameof(JobWorkflowInstanceEntity.DeadlineAt)),
            table.Column(nameof(JobWorkflowInstanceEntity.CurrentCompensationRound)),
            table.Column(nameof(JobWorkflowInstanceEntity.RetentionSeconds)),
            table.Column(nameof(JobWorkflowInstanceEntity.PurgeAfter)),
            table.Column(nameof(JobWorkflowInstanceEntity.CreatedAt)),
            table.Column(nameof(JobWorkflowInstanceEntity.CompletedAt)),
            table.Column(nameof(JobWorkflowInstanceEntity.ChangedAt)),
            table.CompositeIndex([nameof(JobWorkflowInstanceEntity.DeadlineAt), nameof(JobWorkflowInstanceEntity.Id)])
        );
    }
}

/// <summary>The delimited table and columns of <see cref="JobSignalKeyEntity"/>.</summary>
internal sealed record JobSignalKeyRelationalMapping(
    string Table,
    string ScopeKey,
    string SignalName,
    string Occurrence,
    string TenantId,
    string OwnerJobId,
    string WorkflowId,
    string? WorkflowIdIndex,
    string ExpectedVersion,
    string State,
    string PayloadVersion,
    string PayloadDigest,
    string PendingPayload,
    string ReceivedAt,
    string EarlyReplyExpiresAt,
    string ClosedAt,
    string WorkflowDeletedAt,
    string TombstoneExpiresAt
)
{
    public static JobSignalKeyRelationalMapping Create(DbContext dbContext)
    {
        return JobsEntityTable.For<JobSignalKeyEntity>(dbContext).Map(_Create);
    }

    private static JobSignalKeyRelationalMapping _Create(JobsEntityTable table)
    {
        return new JobSignalKeyRelationalMapping(
            table.Name,
            table.Column(nameof(JobSignalKeyEntity.ScopeKey)),
            table.Column(nameof(JobSignalKeyEntity.SignalName)),
            table.Column(nameof(JobSignalKeyEntity.Occurrence)),
            table.Column(nameof(JobSignalKeyEntity.TenantId)),
            table.Column(nameof(JobSignalKeyEntity.OwnerJobId)),
            table.Column(nameof(JobSignalKeyEntity.WorkflowId)),
            table.Index(nameof(JobSignalKeyEntity.WorkflowId)),
            table.Column(nameof(JobSignalKeyEntity.ExpectedVersion)),
            table.Column(nameof(JobSignalKeyEntity.State)),
            table.Column(nameof(JobSignalKeyEntity.PayloadVersion)),
            table.Column(nameof(JobSignalKeyEntity.PayloadDigest)),
            table.Column(nameof(JobSignalKeyEntity.PendingPayload)),
            table.Column(nameof(JobSignalKeyEntity.ReceivedAt)),
            table.Column(nameof(JobSignalKeyEntity.EarlyReplyExpiresAt)),
            table.Column(nameof(JobSignalKeyEntity.ClosedAt)),
            table.Column(nameof(JobSignalKeyEntity.WorkflowDeletedAt)),
            table.Column(nameof(JobSignalKeyEntity.TombstoneExpiresAt))
        );
    }
}

/// <summary>The delimited table and columns of <see cref="JobSignalQuotaBucketEntity"/>.</summary>
internal sealed record JobSignalQuotaBucketRelationalMapping(
    string Table,
    string ScopeKey,
    string SignalName,
    string Revision
)
{
    public static JobSignalQuotaBucketRelationalMapping? TryCreate(DbContext dbContext)
    {
        return JobsEntityTable.TryFor<JobSignalQuotaBucketEntity>(dbContext)?.Map(_Create);
    }

    private static JobSignalQuotaBucketRelationalMapping _Create(JobsEntityTable table)
    {
        return new JobSignalQuotaBucketRelationalMapping(
            table.Name,
            table.Column(nameof(JobSignalQuotaBucketEntity.ScopeKey)),
            table.Column(nameof(JobSignalQuotaBucketEntity.SignalName)),
            table.Column(nameof(JobSignalQuotaBucketEntity.Revision))
        );
    }
}

/// <summary>The delimited table, columns, and workflow index of <see cref="JobCompensationDescriptorEntity"/>.</summary>
internal sealed record JobCompensationDescriptorRelationalMapping(
    string Table,
    string WorkflowId,
    string StepId,
    string Ordinal,
    string IsArmed,
    string State,
    string? WorkflowIdStepOrdinalIndex
)
{
    public static JobCompensationDescriptorRelationalMapping Create(DbContext dbContext)
    {
        return JobsEntityTable.For<JobCompensationDescriptorEntity>(dbContext).Map(_Create);
    }

    private static JobCompensationDescriptorRelationalMapping _Create(JobsEntityTable table)
    {
        return new JobCompensationDescriptorRelationalMapping(
            table.Name,
            table.Column(nameof(JobCompensationDescriptorEntity.WorkflowId)),
            table.Column(nameof(JobCompensationDescriptorEntity.StepId)),
            table.Column(nameof(JobCompensationDescriptorEntity.Ordinal)),
            table.Column(nameof(JobCompensationDescriptorEntity.IsArmed)),
            table.Column(nameof(JobCompensationDescriptorEntity.State)),
            table.CompositeIndex([
                nameof(JobCompensationDescriptorEntity.WorkflowId),
                nameof(JobCompensationDescriptorEntity.StepId),
                nameof(JobCompensationDescriptorEntity.Ordinal),
            ])
        );
    }
}

/// <summary>The delimited columns of a job row's lease, for native SQL that reads the lease in a filter.</summary>
internal sealed record JobsLeaseColumns(
    string Generation,
    string State,
    string ExpiresAt,
    string Holder,
    string TakeoverCount
)
{
    public static JobsLeaseColumns For(JobsEntityTable table) => table.Map(_Create);

    private static JobsLeaseColumns _Create(JobsEntityTable table)
    {
        return new JobsLeaseColumns(
            table.LeaseProperty(nameof(RowLeaseSnapshot.Generation)).Name,
            table.LeaseProperty(nameof(RowLeaseSnapshot.State)).Name,
            table.LeaseProperty(nameof(RowLeaseSnapshot.ExpiresAt)).Name,
            table.LeaseProperty(nameof(RowLeaseSnapshot.Holder)).Name,
            table.LeaseProperty(nameof(RowLeaseSnapshot.TakeoverCount)).Name
        );
    }
}
