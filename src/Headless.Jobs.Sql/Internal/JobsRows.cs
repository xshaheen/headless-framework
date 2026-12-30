// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Fencing;

namespace Headless.Jobs.Internal;

/// <summary>
/// Materializes whole rows, selected with the owning table's <see cref="JobsTable.ColumnList" />, without reflection.
/// </summary>
internal static class JobsRows
{
    public static TimeJobEntity TimeJob(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        // Initializers run in source order, which is the column order.
        return new TimeJobEntity
        {
            Id = row.Guid(),
            Function = row.String(),
            ContractVersion = row.String(),
            CorrelationId = row.NullableString(),
            CausationId = row.NullableString(),
            Description = row.NullableString(),
            InitIdentifier = row.NullableString(),
            TenantId = row.NullableString(),
            Culture = row.NullableString(),
            UICulture = row.NullableString(),
            CreatedAt = row.Instant(),
            UpdatedAt = row.Instant(),
            ChangedAt = row.Instant(),
            BusinessKey = row.NullableString(),
            IntentFingerprint = row.NullableString(),
            FingerprintAlgorithm = row.NullableString(),
            Generation = row.NullableInt64(),
            IsCurrentGeneration = row.NullableBoolean(),
            TraceParent = row.NullableString(),
            Status = row.Enum<JobStatus>(),
            Lease = _Lease(ref row),
            Request = row.NullableBinary(),
            ScheduledAt = row.NullableInstant(),
            AuthoredScheduledAt = row.NullableInstant(),
            ExecutedAt = row.NullableInstant(),
            CancelRequested = row.Boolean(),
            CancelRequestedAt = row.NullableInstant(),
            EligibleAt = row.NullableInstant(),
            IncompatibleBackoffUntil = row.NullableInstant(),
            AttemptStartedAt = row.NullableInstant(),
            OnNodeDeath = row.Enum<NodeDeathPolicy>(),
            ExceptionMessage = row.NullableString(),
            FailureFingerprint = row.NullableString(),
            SkippedReason = row.NullableString(),
            ElapsedMilliseconds = row.Int64(),
            ProgressPercent = row.NullableDouble(),
            ProgressMessage = row.NullableString(),
            ProgressUpdatedAt = row.NullableInstant(),
            Retries = row.Int32(),
            RetryCount = row.Int32(),
            RetryDelays = JobsStoreJson.DeserializeDelays(row.NullableString()),
            ParentId = row.NullableGuid(),
            RunCondition = row.NullableEnum<RunCondition>(),
            WorkflowId = row.NullableGuid(),
            JoinId = row.NullableGuid(),
            JoinPolicy = row.NullableEnum<JoinPolicy>(),
            StepName = row.NullableString(),
            ResultName = row.NullableString(),
            ResultVersion = row.NullableString(),
            DecisionPath = row.NullableString(),
            DeclaredDecisionPaths = JobsStoreJson.DeserializeStrings(row.NullableString()),
            SelectedDecisionPath = row.NullableString(),
            SignalName = row.NullableString(),
            SignalVersion = row.NullableString(),
            SignalOccurrence = row.NullableString(),
            WaitTimeoutTicks = row.NullableInt64(),
            MaxLatenessTicks = row.NullableInt64(),
            WaitArmedAt = row.NullableInstant(),
            HasDirectWaitChild = row.Boolean(),
            HasStaticCompensation = row.Boolean(),
            CompensationForStepId = row.NullableGuid(),
            CompensationOrdinal = row.NullableInt32(),
            CompensationRound = row.NullableInt32(),
            CompensationAttemptTimeoutTicks = row.NullableInt64(),
            RequestedScheduledAt = row.NullableInstant(),
            SchedulePolicyName = row.NullableString(),
        };
    }

    public static CronJobEntity CronJob(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return _CronJob(ref row);
    }

    public static CronJobOccurrenceEntity CronJobOccurrence(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return _CronJobOccurrence(ref row);
    }

    /// <summary>
    /// Reads an occurrence followed by its definition, selected as both tables' columns in that order.
    /// </summary>
    public static CronJobOccurrenceEntity CronJobOccurrenceWithDefinition(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);
        var occurrence = _CronJobOccurrence(ref row);
        occurrence.CronJob = _CronJob(ref row);

        return occurrence;
    }

    public static TAttempt Attempt<TAttempt>(DbDataReader reader)
        where TAttempt : JobAttemptEntity, new()
    {
        var row = new JobsRowReader(reader);

        return new TAttempt
        {
            RunId = row.Guid(),
            Number = row.Int32(),
            OwnerId = row.NullableString(),
            StartedAt = row.NullableInstant(),
            EndedAt = row.NullableInstant(),
            Outcome = row.NullableEnum<JobAttemptOutcome>(),
            ExceptionMessage = row.NullableString(),
            FailureFingerprint = row.NullableString(),
        };
    }

    public static JobIdempotencyReservationEntity IdempotencyReservation(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return new JobIdempotencyReservationEntity
        {
            ScopeKey = row.String(),
            Function = row.String(),
            ContractVersion = row.String(),
            IdempotencyKey = row.String(),
            TenantId = row.NullableString(),
            JobId = row.Guid(),
            ExpiresAt = row.Instant(),
            CreatedAt = row.Instant(),
            UpdatedAt = row.Instant(),
        };
    }

    public static JobWorkflowInstanceEntity WorkflowInstance(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return new JobWorkflowInstanceEntity
        {
            Id = row.Guid(),
            Name = row.String(),
            RootFunction = row.String(),
            Status = row.Enum<JobWorkflowStatus>(),
            Revision = row.Int64(),
            EndReason = row.NullableEnum<JobWorkflowEndReason>(),
            DeadlineAt = row.NullableInstant(),
            CurrentCompensationRound = row.Int32(),
            TenantId = row.NullableString(),
            CorrelationId = row.NullableString(),
            RetentionSeconds = row.NullableInt32(),
            PurgeAfter = row.NullableInstant(),
            CreatedAt = row.Instant(),
            CompletedAt = row.NullableInstant(),
            ChangedAt = row.Instant(),
            CronJobId = row.NullableGuid(),
        };
    }

    public static JobValueEntity JobValue(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return new JobValueEntity
        {
            OwnerKind = row.Enum<JobValueOwnerKind>(),
            OwnerId = row.Guid(),
            ValueKind = row.Enum<JobValueKind>(),
            Name = row.String(),
            Version = row.String(),
            Payload = row.Binary(),
            SavedAt = row.Instant(),
        };
    }

    public static JobSignalKeyEntity SignalKey(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return new JobSignalKeyEntity
        {
            Id = row.Guid(),
            ScopeKey = row.String(),
            SignalName = row.String(),
            Occurrence = row.String(),
            TenantId = row.NullableString(),
            OwnerJobId = row.NullableGuid(),
            WorkflowId = row.NullableGuid(),
            ExpectedVersion = row.NullableString(),
            State = row.Enum<JobSignalKeyState>(),
            PayloadVersion = row.NullableString(),
            PayloadDigest = row.NullableString(),
            PendingPayload = row.NullableBinary(),
            ReceivedAt = row.NullableInstant(),
            EarlyReplyExpiresAt = row.NullableInstant(),
            ClosedAt = row.NullableInstant(),
            WorkflowDeletedAt = row.NullableInstant(),
            TombstoneExpiresAt = row.NullableInstant(),
        };
    }

    public static JobCompensationDescriptorEntity CompensationDescriptor(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return new JobCompensationDescriptorEntity
        {
            Id = row.Guid(),
            WorkflowId = row.Guid(),
            StepId = row.Guid(),
            Ordinal = row.Int32(),
            IsStatic = row.Boolean(),
            IsArmed = row.Boolean(),
            ArmedAt = row.NullableInstant(),
            Function = row.String(),
            ContractVersion = row.String(),
            HasExplicitOperationKey = row.Boolean(),
            OperationKey = row.String(),
            Request = row.NullableBinary(),
            RequestDigest = row.String(),
            RequestPayloadBytes = row.Int32(),
            Description = row.NullableString(),
            Retries = row.Int32(),
            RetryDelays = JobsStoreJson.DeserializeDelays(row.NullableString()),
            Culture = row.NullableString(),
            UICulture = row.NullableString(),
            AttemptTimeoutTicks = row.Int64(),
            State = row.Enum<JobCompensationDescriptorState>(),
            UndoJobId = row.NullableGuid(),
            WaivedBy = row.NullableString(),
            WaivedReason = row.NullableString(),
            WaivedAt = row.NullableInstant(),
            CreatedAt = row.Instant(),
        };
    }

    public static JobWorkflowEventEntity WorkflowEvent(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return new JobWorkflowEventEntity
        {
            WorkflowId = row.Guid(),
            Revision = row.Int64(),
            Kind = row.Enum<JobWorkflowEventKind>(),
            Status = row.Enum<JobWorkflowStatus>(),
            EndReason = row.NullableEnum<JobWorkflowEndReason>(),
            CompensationRound = row.NullableInt32(),
            TargetJobId = row.NullableGuid(),
            Actor = row.NullableString(),
            Reason = row.NullableString(),
            Diagnostics = row.NullableString(),
            OccurredAt = row.Instant(),
        };
    }

    private static CronJobEntity _CronJob(ref JobsRowReader row)
    {
        return new CronJobEntity
        {
            Id = row.Guid(),
            Function = row.String(),
            ContractVersion = row.String(),
            CorrelationId = row.NullableString(),
            CausationId = row.NullableString(),
            Description = row.NullableString(),
            InitIdentifier = row.NullableString(),
            TenantId = row.NullableString(),
            Culture = row.NullableString(),
            UICulture = row.NullableString(),
            CreatedAt = row.Instant(),
            UpdatedAt = row.Instant(),
            ChangedAt = row.Instant(),
            Expression = row.String(),
            TimeZoneId = row.NullableString(),
            IsPaused = row.Boolean(),
            ScheduleRevision = row.Int64(),
            ReconciledThrough = row.Instant(),
            NextDueAt = row.Instant(),
            EvaluationFingerprint = row.NullableString(),
            FingerprintFailureCount = row.Int32(),
            FingerprintRetryAfter = row.NullableInstant(),
            MissedRunGraceSeconds = row.Int32(),
            OnMissedRun = row.Enum<MissedRunPolicy>(),
            OnOverlap = row.Enum<CronOverlapPolicy>(),
            Request = row.NullableBinary(),
            Retries = row.Int32(),
            RetryDelays = JobsStoreJson.DeserializeDelays(row.NullableString()),
            OnNodeDeath = row.Enum<NodeDeathPolicy>(),
            WorkflowTemplate = row.NullableBinary(),
            WorkflowTemplateHash = row.NullableString(),
            SchedulePolicyName = row.NullableString(),
            SchedulePolicyVersion = row.Int64(),
        };
    }

    private static CronJobOccurrenceEntity _CronJobOccurrence(ref JobsRowReader row)
    {
        return new CronJobOccurrenceEntity
        {
            Id = row.Guid(),
            Function = row.String(),
            ContractVersion = row.String(),
            Request = row.NullableBinary(),
            CorrelationId = row.NullableString(),
            CausationId = row.NullableString(),
            TenantId = row.NullableString(),
            Culture = row.NullableString(),
            UICulture = row.NullableString(),
            TraceParent = row.NullableString(),
            Status = row.Enum<JobStatus>(),
            Lease = _Lease(ref row),
            ScheduledAt = row.Instant(),
            CronJobId = row.Guid(),
            ExecutedAt = row.NullableInstant(),
            OnNodeDeath = row.Enum<NodeDeathPolicy>(),
            ExceptionMessage = row.NullableString(),
            FailureFingerprint = row.NullableString(),
            SkippedReason = row.NullableString(),
            Disposition = row.Enum<CronOccurrenceDisposition>(),
            ElapsedMilliseconds = row.Int64(),
            ProgressPercent = row.NullableDouble(),
            ProgressMessage = row.NullableString(),
            ProgressUpdatedAt = row.NullableInstant(),
            RetryCount = row.Int32(),
            RecoveredFrom = row.NullableInstant(),
            CreatedAt = row.Instant(),
            UpdatedAt = row.Instant(),
            ChangedAt = row.Instant(),
            WorkflowInstanceId = row.NullableGuid(),
            IsWorkflowOccurrence = row.Boolean(),
        };
    }

    private static RowLeaseSnapshot _Lease(ref JobsRowReader row)
    {
        return new RowLeaseSnapshot(
            row.Int64(),
            (RowLeaseState)row.Int16(),
            row.NullableInstant(),
            row.NullableString(),
            row.Int32()
        );
    }
}
