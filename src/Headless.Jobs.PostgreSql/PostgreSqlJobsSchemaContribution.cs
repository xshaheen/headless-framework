// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Context;
using Headless.Hosting.Schema;
using Headless.Jobs.Internal;
using Headless.Sql.PostgreSql;

namespace Headless.Jobs.PostgreSql;

/// <summary>
/// The Jobs feature's schema contribution for PostgreSQL: the job, cron, workflow, signal, and compensation tables
/// with their indexes, as idempotent steps the Headless schema runner applies.
/// </summary>
internal static class PostgreSqlJobsSchemaContribution
{
    public const string TablesStepVersion = "1";

    public static SchemaContribution Create(RelationalJobsOptions providerOptions, JobsStorageOptions storageOptions)
    {
        var dialect = PostgreSqlDialect.Instance;
        var tables = new JobsRelationalTables(dialect, storageOptions.Schema);
        var sql = string.Join(
            "\n\n",
            _TimeJobs(tables),
            _CronJobs(tables),
            _CronJobOccurrences(tables),
            _IdempotencyReservations(tables),
            _Attempts(tables.TimeJobAttempts, tables.TimeJobs, tables.TimeJobs.Id),
            _Attempts(tables.CronJobOccurrenceAttempts, tables.CronJobOccurrences, tables.CronJobOccurrences.Id),
            _WorkflowInstances(tables),
            _JobValues(tables),
            _SignalKeys(tables),
            _SignalQuotaBuckets(tables),
            _CompensationDescriptors(tables),
            _WorkflowEvents(tables),
            _SchedulePolicies(tables)
        );

        return new SchemaContribution(
            feature: "Jobs",
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: () => providerOptions.CreateConnection(dialect),
            schema: storageOptions.Schema,
            steps: [new SchemaStep(TablesStepVersion, "Create the job, workflow, and signal tables.", sql)],
            // Cron definitions and schedule policies declared in code are written by a deploy step, so a reset keeps them.
            hostStateTables: [tables.CronJobs.TableName, tables.SchedulePolicies.TableName],
            // Parents come first: purge and delete walk this list backwards.
            objects:
            [
                SchemaObject.Table(tables.SchedulePolicies.TableName),
                SchemaObject.Table(tables.CronJobs.TableName),
                SchemaObject.Table(tables.CronJobOccurrences.TableName),
                SchemaObject.Table(tables.TimeJobs.TableName),
                SchemaObject.Table(tables.TimeJobAttempts.TableName),
                SchemaObject.Table(tables.CronJobOccurrenceAttempts.TableName),
                SchemaObject.Table(tables.IdempotencyReservations.TableName),
                SchemaObject.Table(tables.WorkflowInstances.TableName),
                SchemaObject.Table(tables.JobValues.TableName),
                SchemaObject.Table(tables.SignalKeys.TableName),
                SchemaObject.Table(tables.SignalQuotaBuckets.TableName),
                SchemaObject.Table(tables.CompensationDescriptors.TableName),
                SchemaObject.Table(tables.WorkflowEvents.TableName),
            ]
        );
    }

    private static string _TimeJobs(JobsRelationalTables tables)
    {
        var t = tables.TimeJobs;
        var idle = $"{t.Status} IN ('Idle', 'Queued')";
        var currentKey = $"{t.BusinessKey} IS NOT NULL";

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.Id} uuid NOT NULL,
                {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                {t.CorrelationId} {_Key(CausalScope.IdMaxLength)} NULL,
                {t.CausationId} text NULL,
                {t.Description} text NULL,
                {t.InitIdentifier} text NULL,
                {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                {t.Culture} {_Text(JobContract.CultureMaxLength)} NULL,
                {t.UICulture} {_Text(JobContract.CultureMaxLength)} NULL,
                {t.CreatedAt} timestamptz NOT NULL,
                {t.UpdatedAt} timestamptz NOT NULL,
                {t.ChangedAt} timestamptz NOT NULL DEFAULT (clock_timestamp()),
                {t.BusinessKey} {_Key(JobKey.MaxLength)} NULL,
                {t.IntentFingerprint} {_Key(64)} NULL,
                {t.FingerprintAlgorithm} {_Key(16)} NULL,
                {t.Generation} bigint NULL,
                {t.IsCurrentGeneration} boolean NULL,
                {t.TraceParent} {_Text(JobTraceParent.MaxLength)} NULL,
                {t.Status} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.LeaseGeneration} bigint NOT NULL DEFAULT 0,
                {t.LeaseState} smallint NOT NULL DEFAULT 0,
                {t.LeaseExpiresAt} timestamptz NULL,
                {t.LeaseHolder} {_Key(JobsColumnLengths.OwnerId)} NULL,
                {t.LeaseTakeoverCount} integer NOT NULL DEFAULT 0,
                {t.Request} bytea NULL,
                {t.ScheduledAt} timestamptz NULL,
                {t.AuthoredScheduledAt} timestamptz NULL,
                {t.ExecutedAt} timestamptz NULL,
                {t.CancelRequested} boolean NOT NULL DEFAULT FALSE,
                {t.CancelRequestedAt} timestamptz NULL,
                {t.EligibleAt} timestamptz NULL,
                {t.IncompatibleBackoffUntil} timestamptz NULL,
                {t.AttemptStartedAt} timestamptz NULL,
                {t.OnNodeDeath} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.ExceptionMessage} text NULL,
                {t.FailureFingerprint} {_Key(JobFailureFingerprints.MaxLength)} NULL,
                {t.SkippedReason} text NULL,
                {t.ElapsedMilliseconds} bigint NOT NULL,
                {t.ProgressPercent} double precision NULL,
                {t.ProgressMessage} {_Text(JobProgress.MessageMaxLength)} NULL,
                {t.ProgressUpdatedAt} timestamptz NULL,
                {t.Retries} integer NOT NULL,
                {t.RetryCount} integer NOT NULL,
                {t.RetryDelays} text NULL,
                {t.ParentId} uuid NULL,
                {t.RunCondition} {_Text(JobsColumnLengths.Enum)} NULL,
                {t.WorkflowId} uuid NULL,
                {t.JoinId} uuid NULL,
                {t.JoinPolicy} {_Text(JobsColumnLengths.Enum)} NULL,
                {t.StepName} {_Key(JobContract.NameMaxLength)} NULL,
                {t.ResultName} {_Key(JobContract.NameMaxLength)} NULL,
                {t.ResultVersion} {_Key(JobContract.VersionMaxLength)} NULL,
                {t.DecisionPath} {_Key(JobContract.NameMaxLength)} NULL,
                {t.DeclaredDecisionPaths} text NULL,
                {t.SelectedDecisionPath} {_Key(JobContract.NameMaxLength)} NULL,
                {t.SignalName} {_Key(JobContract.NameMaxLength)} NULL,
                {t.SignalVersion} {_Key(JobContract.VersionMaxLength)} NULL,
                {t.SignalOccurrence} {_Key(JobContract.NameMaxLength)} NULL,
                {t.WaitTimeoutTicks} bigint NULL,
                {t.MaxLatenessTicks} bigint NULL,
                {t.WaitArmedAt} timestamptz NULL,
                {t.HasDirectWaitChild} boolean NOT NULL DEFAULT FALSE,
                {t.HasStaticCompensation} boolean NOT NULL DEFAULT FALSE,
                {t.CompensationForStepId} uuid NULL,
                {t.CompensationOrdinal} integer NULL,
                {t.CompensationRound} integer NULL,
                {t.CompensationAttemptTimeoutTicks} bigint NULL,
                {t.RequestedScheduledAt} timestamptz NULL,
                {t.SchedulePolicyName} {_Key(JobContract.NameMaxLength)} NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.Id}),
                CONSTRAINT {t.Identifier(t.KeyedMetadataCheck)} CHECK (
                    ({t.BusinessKey} IS NULL AND {t.IntentFingerprint} IS NULL AND {t.FingerprintAlgorithm} IS NULL
                        AND {t.Generation} IS NULL AND {t.IsCurrentGeneration} IS NULL)
                    OR ({t.BusinessKey} IS NOT NULL AND {t.BusinessKey} <> '' AND {t.IntentFingerprint} IS NOT NULL
                        AND {t.IntentFingerprint} <> '' AND {t.FingerprintAlgorithm} IS NOT NULL
                        AND {t.FingerprintAlgorithm} <> '' AND {t.Generation} IS NOT NULL AND {t.Generation} > 0
                        AND {t.IsCurrentGeneration} IS NOT NULL AND {t.ParentId} IS NULL AND {t.RunCondition} IS NULL
                        AND {t.WorkflowId} IS NULL)
                ),
                CONSTRAINT {t.Identifier(t.ParentForeignKey)} FOREIGN KEY ({t.ParentId})
                    REFERENCES {t.Sql} ({t.Id}) ON DELETE NO ACTION
            );

            {_Index(t, t.ParentIdIndex, t.ParentId)}
            {_Index(t, t.ScheduledAtIndex, $"{t.ScheduledAt}, {t.Id}, {t.Status}")}
            {_Index(t, t.FunctionIndex, $"{t.Function}, {t.Id}")}
            {_Index(t, t.CorrelationIdIndex, t.CorrelationId)}
            {_Index(t, t.ChangedAtIndex, $"{t.ChangedAt}, {t.Id}")}
            {_Index(t, t.ClaimableIndex, $"{t.ScheduledAt}, {t.Id}", idle)}
            {_Index(t, t.JoinIdIndex, t.JoinId, $"{t.JoinId} IS NOT NULL")}
            {_Index(t, t.WorkflowIdIndex, t.WorkflowId, $"{t.WorkflowId} IS NOT NULL")}
            {_Index(
                t,
                t.WorkflowResultNameIndex,
                $"{t.WorkflowId}, {t.ResultName}",
                $"{t.WorkflowId} IS NOT NULL AND {t.ResultName} IS NOT NULL"
            )}
            {_Index(t, t.IdleChildrenIndex, t.ParentId, $"{t.Status} = 'Idle' AND {t.ParentId} IS NOT NULL")}
            {_Unique(
                t,
                t.CompensationStepIndex,
                $"{t.CompensationForStepId}, {t.CompensationOrdinal}",
                $"{t.CompensationForStepId} IS NOT NULL"
            )}
            {_Index(
                t,
                t.DispatchGraceIndex,
                $"{t.EligibleAt}, {t.Id}",
                $"{t.WorkflowId} IS NOT NULL AND {t.EligibleAt} IS NOT NULL AND {idle}"
            )}
            {_Index(
                t,
                t.RetentionIndex,
                $"{t.Status}, {t.ExecutedAt}, {t.Id}",
                $"{t.ExecutedAt} IS NOT NULL AND {t.ParentId} IS NULL AND {t.WorkflowId} IS NULL AND {t.BusinessKey} IS NULL"
            )}
            {_Index(t, t.StatusScheduledAtIndex, $"{t.Status}, {t.ScheduledAt}", $"{t.Status} <> 'Succeeded'")}
            {_Index(
                t,
                t.FailureGroupIndex,
                $"{t.Function}, {t.FailureFingerprint}, {t.Status}",
                $"{t.FailureFingerprint} IS NOT NULL"
            )}
            {_Unique(
                t,
                t.TenantKeyGenerationIndex,
                $"{t.TenantId}, {t.Function}, {t.BusinessKey}, {t.Generation}",
                $"{currentKey} AND {t.TenantId} IS NOT NULL"
            )}
            {_Unique(
                t,
                t.SystemKeyGenerationIndex,
                $"{t.Function}, {t.BusinessKey}, {t.Generation}",
                $"{currentKey} AND {t.TenantId} IS NULL"
            )}
            {_Unique(
                t,
                t.TenantCurrentKeyIndex,
                $"{t.TenantId}, {t.Function}, {t.BusinessKey}",
                $"{currentKey} AND {t.TenantId} IS NOT NULL AND {t.IsCurrentGeneration} = TRUE"
            )}
            {_Unique(
                t,
                t.SystemCurrentKeyIndex,
                $"{t.Function}, {t.BusinessKey}",
                $"{currentKey} AND {t.TenantId} IS NULL AND {t.IsCurrentGeneration} = TRUE"
            )}
            {_Index(t, t.ActiveLeaseIndex, t.Status, $"{t.LeaseState} = 1")}
            {_Index(t, t.TenantIdIndex, $"{t.TenantId}, {t.ScheduledAt}, {t.Id}", $"{t.TenantId} IS NOT NULL")}
            {_Index(t, t.PayloadIndex, t.Id, $"{t.Request} IS NOT NULL")}
            """;
    }

    private static string _CronJobs(JobsRelationalTables tables)
    {
        var t = tables.CronJobs;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.Id} uuid NOT NULL,
                {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                {t.CorrelationId} {_Key(CausalScope.IdMaxLength)} NULL,
                {t.CausationId} text NULL,
                {t.Description} text NULL,
                {t.InitIdentifier} text NULL,
                {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                {t.Culture} {_Text(JobContract.CultureMaxLength)} NULL,
                {t.UICulture} {_Text(JobContract.CultureMaxLength)} NULL,
                {t.CreatedAt} timestamptz NOT NULL,
                {t.UpdatedAt} timestamptz NOT NULL,
                {t.ChangedAt} timestamptz NOT NULL DEFAULT (clock_timestamp()),
                {t.Expression} text NOT NULL,
                {t.TimeZoneId} {_Text(128)} NULL,
                {t.IsPaused} boolean NOT NULL DEFAULT FALSE,
                {t.ScheduleRevision} bigint NOT NULL DEFAULT 0,
                {t.ReconciledThrough} timestamptz NOT NULL,
                {t.NextDueAt} timestamptz NOT NULL,
                {t.EvaluationFingerprint} {_Key(128)} NULL,
                {t.FingerprintFailureCount} integer NOT NULL DEFAULT 0,
                {t.FingerprintRetryAfter} timestamptz NULL,
                {t.MissedRunGraceSeconds} integer NOT NULL,
                {t.OnMissedRun} {_Text(JobsColumnLengths.Enum)} NOT NULL DEFAULT 'Coalesce',
                {t.OnOverlap} {_Text(JobsColumnLengths.Enum)} NOT NULL DEFAULT 'Allow',
                {t.Request} bytea NULL,
                {t.Retries} integer NOT NULL,
                {t.RetryDelays} text NULL,
                {t.OnNodeDeath} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.WorkflowTemplate} bytea NULL,
                {t.WorkflowTemplateHash} {_Text(64)} NULL,
                {t.SchedulePolicyName} {_Key(JobContract.NameMaxLength)} NULL,
                {t.SchedulePolicyVersion} bigint NOT NULL DEFAULT 0,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.Id})
            );

            {_Index(t, t.NextDueIndex, $"{t.IsPaused}, {t.NextDueAt}")}
            {_Index(t, t.EvaluationFingerprintIndex, t.EvaluationFingerprint)}
            {_Index(t, t.FingerprintRetryIndex, $"{t.FingerprintRetryAfter}, {t.Id}")}
            {_Index(t, t.ExpressionIndex, t.Expression)}
            {_Index(t, t.FunctionExpressionIndex, $"{t.Function}, {t.Expression}")}
            {_Index(t, t.ChangedAtIndex, $"{t.ChangedAt}, {t.Id}")}
            """;
    }

    private static string _CronJobOccurrences(JobsRelationalTables tables)
    {
        var t = tables.CronJobOccurrences;
        var cron = tables.CronJobs;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.Id} uuid NOT NULL,
                {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                {t.Request} bytea NULL,
                {t.CorrelationId} {_Key(CausalScope.IdMaxLength)} NULL,
                {t.CausationId} text NULL,
                {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                {t.Culture} {_Text(JobContract.CultureMaxLength)} NULL,
                {t.UICulture} {_Text(JobContract.CultureMaxLength)} NULL,
                {t.TraceParent} {_Text(JobTraceParent.MaxLength)} NULL,
                {t.Status} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.LeaseGeneration} bigint NOT NULL DEFAULT 0,
                {t.LeaseState} smallint NOT NULL DEFAULT 0,
                {t.LeaseExpiresAt} timestamptz NULL,
                {t.LeaseHolder} {_Key(JobsColumnLengths.OwnerId)} NULL,
                {t.LeaseTakeoverCount} integer NOT NULL DEFAULT 0,
                {t.ScheduledAt} timestamptz NOT NULL,
                {t.CronJobId} uuid NOT NULL,
                {t.ExecutedAt} timestamptz NULL,
                {t.OnNodeDeath} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.ExceptionMessage} text NULL,
                {t.FailureFingerprint} {_Key(JobFailureFingerprints.MaxLength)} NULL,
                {t.SkippedReason} text NULL,
                {t.Disposition} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.ElapsedMilliseconds} bigint NOT NULL,
                {t.ProgressPercent} double precision NULL,
                {t.ProgressMessage} {_Text(JobProgress.MessageMaxLength)} NULL,
                {t.ProgressUpdatedAt} timestamptz NULL,
                {t.RetryCount} integer NOT NULL,
                {t.RecoveredFrom} timestamptz NULL,
                {t.CreatedAt} timestamptz NOT NULL,
                {t.UpdatedAt} timestamptz NOT NULL,
                {t.ChangedAt} timestamptz NOT NULL DEFAULT (clock_timestamp()),
                {t.WorkflowInstanceId} uuid NULL,
                {t.IsWorkflowOccurrence} boolean NOT NULL DEFAULT FALSE,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.Id}),
                CONSTRAINT {t.Identifier(t.CronJobForeignKey)} FOREIGN KEY ({t.CronJobId})
                    REFERENCES {cron.Sql} ({cron.Id}) ON DELETE CASCADE
            );

            {_Index(
                t,
                t.CronJobScheduledAtIndex,
                $"{t.CronJobId}, {t.ScheduledAt} DESC, {t.Id} DESC, {t.Status}, {t.ExecutedAt}, {t.WorkflowInstanceId}"
            )}
            {_Index(t, t.ScheduledAtIndex, $"{t.ScheduledAt}, {t.Id}, {t.Status}")}
            {_Index(t, t.ClaimableIndex, $"{t.ScheduledAt}, {t.Id}", $"{t.Status} IN ('Idle', 'Queued')")}
            {_Unique(
                t,
                t.LiveInstantIndex,
                $"{t.CronJobId}, {t.ScheduledAt}",
                $"{t.Status} IN ('Idle', 'Queued', 'InProgress')"
            )}
            {_Index(t, t.RetentionIndex, $"{t.Status}, {t.ExecutedAt}, {t.Id}", $"{t.ExecutedAt} IS NOT NULL")}
            {_Index(t, t.StatusScheduledAtIndex, $"{t.Status}, {t.ScheduledAt}", $"{t.Status} <> 'Succeeded'")}
            {_Index(
                t,
                t.FailureGroupIndex,
                $"{t.Function}, {t.FailureFingerprint}, {t.Status}",
                $"{t.FailureFingerprint} IS NOT NULL"
            )}
            {_Index(t, t.FunctionIndex, $"{t.Function}, {t.Id}")}
            {_Index(t, t.CorrelationIdIndex, t.CorrelationId)}
            {_Index(t, t.ChangedAtIndex, $"{t.ChangedAt}, {t.Id}")}
            {_Index(t, t.ActiveLeaseIndex, t.Status, $"{t.LeaseState} = 1")}
            {_Index(t, t.TenantIdIndex, $"{t.TenantId}, {t.ScheduledAt}, {t.Id}", $"{t.TenantId} IS NOT NULL")}
            """;
    }

    private static string _IdempotencyReservations(JobsRelationalTables tables)
    {
        var t = tables.IdempotencyReservations;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.ScopeKey} {_Key(_ScopeKeyMaxLength)} NOT NULL,
                {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                {t.IdempotencyKey} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                {t.JobId} uuid NOT NULL,
                {t.ExpiresAt} timestamptz NOT NULL,
                {t.CreatedAt} timestamptz NOT NULL,
                {t.UpdatedAt} timestamptz NOT NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)}
                    PRIMARY KEY ({t.ScopeKey}, {t.Function}, {t.ContractVersion}, {t.IdempotencyKey})
            );

            {_Index(t, t.ExpiresAtIndex, t.ExpiresAt)}
            """;
    }

    private static string _Attempts(JobAttemptsTable t, JobsTable runs, string runId)
    {
        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.RunId} uuid NOT NULL,
                {t.Number} integer NOT NULL,
                {t.OwnerId} text NULL,
                {t.StartedAt} timestamptz NULL,
                {t.EndedAt} timestamptz NULL,
                {t.Outcome} {_Text(JobsColumnLengths.Enum)} NULL,
                {t.ExceptionMessage} text NULL,
                {t.FailureFingerprint} {_Key(JobFailureFingerprints.MaxLength)} NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.RunId}, {t.Number}),
                CONSTRAINT {t.Identifier(t.RunForeignKey)} FOREIGN KEY ({t.RunId})
                    REFERENCES {runs.Sql} ({runId}) ON DELETE CASCADE
            );

            {_Index(t, t.StartedAtIndex, $"{t.StartedAt}, {t.RunId}", $"{t.StartedAt} IS NOT NULL")}
            """;
    }

    private static string _WorkflowInstances(JobsRelationalTables tables)
    {
        var t = tables.WorkflowInstances;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.Id} uuid NOT NULL,
                {t.Name} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.RootFunction} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.Status} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.Revision} bigint NOT NULL DEFAULT 1,
                {t.EndReason} {_Text(JobsColumnLengths.Enum)} NULL,
                {t.DeadlineAt} timestamptz NULL,
                {t.CurrentCompensationRound} integer NOT NULL DEFAULT 0,
                {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                {t.CorrelationId} {_Key(CausalScope.IdMaxLength)} NULL,
                {t.RetentionSeconds} integer NULL,
                {t.PurgeAfter} timestamptz NULL,
                {t.CreatedAt} timestamptz NOT NULL,
                {t.CompletedAt} timestamptz NULL,
                {t.ChangedAt} timestamptz NOT NULL DEFAULT (clock_timestamp()),
                {t.CronJobId} uuid NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.Id})
            );

            {_Index(t, t.StatusIndex, $"{t.Status}, {t.CreatedAt}")}
            {_Index(t, t.CronJobIdIndex, $"{t.CronJobId}, {t.Status}")}
            {_Index(
                t,
                t.DeadlineIndex,
                $"{t.DeadlineAt}, {t.Id}",
                $"{t.Status} = 'Running' AND {t.EndReason} IS NULL AND {t.DeadlineAt} IS NOT NULL"
            )}
            {_Index(
                t,
                t.PurgeAfterIndex,
                $"{t.PurgeAfter}, {t.Id}",
                $"{t.PurgeAfter} IS NOT NULL AND {t.Status} IN ('Succeeded', 'Failed', 'Cancelled', 'Compensated', 'Resolved', 'Skipped')"
            )}
            {_Index(t, t.ChangedAtIndex, $"{t.ChangedAt}, {t.Id}")}
            """;
    }

    private static string _JobValues(JobsRelationalTables tables)
    {
        var t = tables.JobValues;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.OwnerKind} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.OwnerId} uuid NOT NULL,
                {t.ValueKind} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.Name} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.Version} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                {t.Payload} bytea NOT NULL,
                {t.SavedAt} timestamptz NOT NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)}
                    PRIMARY KEY ({t.OwnerKind}, {t.OwnerId}, {t.ValueKind}, {t.Name})
            );
            """;
    }

    private static string _SignalKeys(JobsRelationalTables tables)
    {
        var t = tables.SignalKeys;
        var unmatched = $"{t.State} = 'Unmatched' AND {t.OwnerJobId} IS NULL";

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.Id} uuid NOT NULL,
                {t.ScopeKey} {_Key(_ScopeKeyMaxLength)} NOT NULL,
                {t.SignalName} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.Occurrence} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                {t.OwnerJobId} uuid NULL,
                {t.WorkflowId} uuid NULL,
                {t.ExpectedVersion} {_Key(JobContract.VersionMaxLength)} NULL,
                {t.State} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.PayloadVersion} {_Key(JobContract.VersionMaxLength)} NULL,
                {t.PayloadDigest} {_Key(64)} NULL,
                {t.PendingPayload} bytea NULL,
                {t.ReceivedAt} timestamptz NULL,
                {t.EarlyReplyExpiresAt} timestamptz NULL,
                {t.ClosedAt} timestamptz NULL,
                {t.WorkflowDeletedAt} timestamptz NULL,
                {t.TombstoneExpiresAt} timestamptz NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.Id})
            );

            {_Unique(t, t.KeyIndex, $"{t.ScopeKey}, {t.SignalName}, {t.Occurrence}")}
            {_Index(t, t.OwnerJobIdIndex, t.OwnerJobId, $"{t.OwnerJobId} IS NOT NULL")}
            {_Index(t, t.PendingPayloadIndex, t.Id, $"{t.PendingPayload} IS NOT NULL")}
            {_Index(t, t.WorkflowIdIndex, t.WorkflowId, $"{t.WorkflowId} IS NOT NULL")}
            {_Index(t, t.UnmatchedIndex, $"{t.ScopeKey}, {t.SignalName}, {t.EarlyReplyExpiresAt}", unmatched)}
            {_Index(
                t,
                t.UnmatchedReceivedAtIndex,
                $"{t.ReceivedAt}, {t.ScopeKey}, {t.SignalName}, {t.Occurrence}",
                unmatched
            )}
            {_Index(
                t,
                t.EarlyReplyExpiresAtIndex,
                t.EarlyReplyExpiresAt,
                $"{unmatched} AND {t.EarlyReplyExpiresAt} IS NOT NULL"
            )}
            {_Index(
                t,
                t.TombstoneExpiresAtIndex,
                t.TombstoneExpiresAt,
                $"{t.OwnerJobId} IS NULL AND {t.TombstoneExpiresAt} IS NOT NULL"
            )}
            """;
    }

    private static string _SignalQuotaBuckets(JobsRelationalTables tables)
    {
        var t = tables.SignalQuotaBuckets;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.ScopeKey} {_Key(_ScopeKeyMaxLength)} NOT NULL,
                {t.SignalName} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.Revision} bigint NOT NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.ScopeKey}, {t.SignalName})
            );
            """;
    }

    private static string _CompensationDescriptors(JobsRelationalTables tables)
    {
        var t = tables.CompensationDescriptors;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.Id} uuid NOT NULL,
                {t.WorkflowId} uuid NOT NULL,
                {t.StepId} uuid NOT NULL,
                {t.Ordinal} integer NOT NULL,
                {t.IsStatic} boolean NOT NULL DEFAULT FALSE,
                {t.IsArmed} boolean NOT NULL DEFAULT FALSE,
                {t.ArmedAt} timestamptz NULL,
                {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                {t.HasExplicitOperationKey} boolean NOT NULL DEFAULT FALSE,
                {t.OperationKey} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.Request} bytea NULL,
                {t.RequestDigest} {_Key(64)} NOT NULL,
                {t.RequestPayloadBytes} integer NOT NULL DEFAULT 0,
                {t.Description} text NULL,
                {t.Retries} integer NOT NULL,
                {t.RetryDelays} text NULL,
                {t.Culture} {_Text(JobContract.CultureMaxLength)} NULL,
                {t.UICulture} {_Text(JobContract.CultureMaxLength)} NULL,
                {t.AttemptTimeoutTicks} bigint NOT NULL,
                {t.State} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.UndoJobId} uuid NULL,
                {t.WaivedBy} {_Text(JobWorkflowRepair.ActorMaxLength)} NULL,
                {t.WaivedReason} {_Text(JobWorkflowRepair.ReasonMaxLength)} NULL,
                {t.WaivedAt} timestamptz NULL,
                {t.CreatedAt} timestamptz NOT NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.Id})
            );

            {_Unique(t, t.StepOrdinalIndex, $"{t.StepId}, {t.Ordinal}")}
            {_Unique(t, t.IdentityIndex, $"{t.StepId}, {t.Function}, {t.HasExplicitOperationKey}, {t.OperationKey}")}
            {_Index(t, t.WorkflowStepIndex, $"{t.WorkflowId}, {t.StepId}, {t.Ordinal}")}
            {_Index(t, t.UndoJobIdIndex, t.UndoJobId, $"{t.UndoJobId} IS NOT NULL")}
            {_Index(t, t.PayloadIndex, t.StepId, $"{t.Request} IS NOT NULL")}
            """;
    }

    private static string _WorkflowEvents(JobsRelationalTables tables)
    {
        var t = tables.WorkflowEvents;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.WorkflowId} uuid NOT NULL,
                {t.Revision} bigint NOT NULL,
                {t.Kind} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.Status} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                {t.EndReason} {_Text(JobsColumnLengths.Enum)} NULL,
                {t.CompensationRound} integer NULL,
                {t.TargetJobId} uuid NULL,
                {t.Actor} {_Key(JobWorkflowRepair.ActorMaxLength)} NULL,
                {t.Reason} {_Text(JobWorkflowRepair.ReasonMaxLength)} NULL,
                {t.Diagnostics} {_Text(JobWorkflowEventEntity.DiagnosticsMaxLength)} NULL,
                {t.OccurredAt} timestamptz NOT NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.WorkflowId}, {t.Revision})
            );
            """;
    }

    // A tenant-scoped or system scope key is a two-character prefix followed by the tenant id.
    private const int _ScopeKeyMaxLength = 2 + JobsTenancyOptions.TenantIdMaxLength;

    private static string _SchedulePolicies(JobsRelationalTables tables)
    {
        var t = tables.SchedulePolicies;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.Name} {_Key(JobContract.NameMaxLength)} NOT NULL,
                {t.Version} bigint NOT NULL,
                {t.SeedOwner} text NULL,
                {t.Definition} text NOT NULL,
                {t.CreatedAt} timestamptz NOT NULL,
                {t.UpdatedAt} timestamptz NOT NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.Name})
            );
            """;
    }

    private static string _Text(int length) => string.Create(CultureInfo.InvariantCulture, $"varchar({length})");

    // Key text compares byte for byte, as SQL Server's _BIN2 columns do, whatever the database's default collation is.
    private static string _Key(int length) => _Text(length) + " COLLATE \"C\"";

    private static string _Index(JobsTable table, string name, string columns, string? filter = null)
    {
        return _CreateIndex("INDEX", table, name, columns, filter);
    }

    private static string _Unique(JobsTable table, string name, string columns, string? filter = null)
    {
        return _CreateIndex("UNIQUE INDEX", table, name, columns, filter);
    }

    private static string _CreateIndex(string kind, JobsTable table, string name, string columns, string? filter)
    {
        var where = filter is null ? "" : $" WHERE {filter}";

        return $"CREATE {kind} IF NOT EXISTS {table.Identifier(name)} ON {table.Sql} ({columns}){where};";
    }
}
