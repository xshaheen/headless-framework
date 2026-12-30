// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Jobs.Internal;
using Headless.Sql.Sqlite;

namespace Headless.Jobs.Sqlite;

/// <summary>
/// The Jobs feature's schema contribution for SQLite: the job, cron, workflow, signal, and compensation tables with
/// their indexes, as idempotent steps the Headless schema runner applies.
/// </summary>
internal static class SqliteJobsSchemaContribution
{
    public const string TablesStepVersion = "1";

    // The dialect's database clock: fixed-width UTC text, so a defaulted instant orders with written ones.
    private const string _Now = "(strftime('%Y-%m-%d %H:%M:%f', 'now') || '000+00:00')";

    public static SchemaContribution Create(RelationalJobsOptions providerOptions, JobsStorageOptions storageOptions)
    {
        var dialect = SqliteDialect.Instance;
        var schema = storageOptions.Schema;
        var tables = new JobsRelationalTables(dialect, schema);
        // SQLite has no schemas: the schema is a prefix of each table's name, so the stored table is named with it.
        string stored(JobsTable table) => SqliteDialect.QualifiedName(schema, table.TableName);

        // TEXT compares with SQLite's BINARY collation, so keys match ordinally, as PostgreSQL's "C" and SQL Server's
        // _BIN2 key columns do. Instants and GUIDs are text, booleans are 0 or 1, and list columns are JSON text.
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
            dialect: SqliteSchemaDialect.Instance,
            createConnection: () => providerOptions.CreateConnection(dialect),
            schema: schema,
            steps: [new SchemaStep(TablesStepVersion, "Create the job, workflow, and signal tables.", sql)],
            // Cron definitions and schedule policies declared in code are written by a deploy step, so a reset keeps them.
            hostStateTables: [stored(tables.CronJobs), stored(tables.SchedulePolicies)],
            // Parents come first: purge and delete walk this list backwards.
            objects:
            [
                SchemaObject.Table(stored(tables.SchedulePolicies)),
                SchemaObject.Table(stored(tables.CronJobs)),
                SchemaObject.Table(stored(tables.CronJobOccurrences)),
                SchemaObject.Table(stored(tables.TimeJobs)),
                SchemaObject.Table(stored(tables.TimeJobAttempts)),
                SchemaObject.Table(stored(tables.CronJobOccurrenceAttempts)),
                SchemaObject.Table(stored(tables.IdempotencyReservations)),
                SchemaObject.Table(stored(tables.WorkflowInstances)),
                SchemaObject.Table(stored(tables.JobValues)),
                SchemaObject.Table(stored(tables.SignalKeys)),
                SchemaObject.Table(stored(tables.SignalQuotaBuckets)),
                SchemaObject.Table(stored(tables.CompensationDescriptors)),
                SchemaObject.Table(stored(tables.WorkflowEvents)),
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
                {t.Id} TEXT NOT NULL,
                {t.Function} TEXT NOT NULL,
                {t.ContractVersion} TEXT NOT NULL,
                {t.CorrelationId} TEXT NULL,
                {t.CausationId} TEXT NULL,
                {t.Description} TEXT NULL,
                {t.InitIdentifier} TEXT NULL,
                {t.TenantId} TEXT NULL,
                {t.Culture} TEXT NULL,
                {t.UICulture} TEXT NULL,
                {t.CreatedAt} TEXT NOT NULL,
                {t.UpdatedAt} TEXT NOT NULL,
                {t.ChangedAt} TEXT NOT NULL DEFAULT {_Now},
                {t.BusinessKey} TEXT NULL,
                {t.IntentFingerprint} TEXT NULL,
                {t.FingerprintAlgorithm} TEXT NULL,
                {t.Generation} INTEGER NULL,
                {t.IsCurrentGeneration} INTEGER NULL,
                {t.TraceParent} TEXT NULL,
                {t.Status} TEXT NOT NULL,
                {t.LeaseGeneration} INTEGER NOT NULL DEFAULT 0,
                {t.LeaseState} INTEGER NOT NULL DEFAULT 0,
                {t.LeaseExpiresAt} TEXT NULL,
                {t.LeaseHolder} TEXT NULL,
                {t.LeaseTakeoverCount} INTEGER NOT NULL DEFAULT 0,
                {t.Request} BLOB NULL,
                {t.ScheduledAt} TEXT NULL,
                {t.AuthoredScheduledAt} TEXT NULL,
                {t.ExecutedAt} TEXT NULL,
                {t.CancelRequested} INTEGER NOT NULL DEFAULT 0,
                {t.CancelRequestedAt} TEXT NULL,
                {t.EligibleAt} TEXT NULL,
                {t.IncompatibleBackoffUntil} TEXT NULL,
                {t.AttemptStartedAt} TEXT NULL,
                {t.OnNodeDeath} TEXT NOT NULL,
                {t.ExceptionMessage} TEXT NULL,
                {t.FailureFingerprint} TEXT NULL,
                {t.SkippedReason} TEXT NULL,
                {t.ElapsedMilliseconds} INTEGER NOT NULL,
                {t.ProgressPercent} REAL NULL,
                {t.ProgressMessage} TEXT NULL,
                {t.ProgressUpdatedAt} TEXT NULL,
                {t.Retries} INTEGER NOT NULL,
                {t.RetryCount} INTEGER NOT NULL,
                {t.RetryDelays} TEXT NULL,
                {t.ParentId} TEXT NULL,
                {t.RunCondition} TEXT NULL,
                {t.WorkflowId} TEXT NULL,
                {t.JoinId} TEXT NULL,
                {t.JoinPolicy} TEXT NULL,
                {t.StepName} TEXT NULL,
                {t.ResultName} TEXT NULL,
                {t.ResultVersion} TEXT NULL,
                {t.DecisionPath} TEXT NULL,
                {t.DeclaredDecisionPaths} TEXT NULL,
                {t.SelectedDecisionPath} TEXT NULL,
                {t.SignalName} TEXT NULL,
                {t.SignalVersion} TEXT NULL,
                {t.SignalOccurrence} TEXT NULL,
                {t.WaitTimeoutTicks} INTEGER NULL,
                {t.MaxLatenessTicks} INTEGER NULL,
                {t.WaitArmedAt} TEXT NULL,
                {t.HasDirectWaitChild} INTEGER NOT NULL DEFAULT 0,
                {t.HasStaticCompensation} INTEGER NOT NULL DEFAULT 0,
                {t.CompensationForStepId} TEXT NULL,
                {t.CompensationOrdinal} INTEGER NULL,
                {t.CompensationRound} INTEGER NULL,
                {t.CompensationAttemptTimeoutTicks} INTEGER NULL,
                {t.RequestedScheduledAt} TEXT NULL,
                {t.SchedulePolicyName} TEXT NULL,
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
                $"{currentKey} AND {t.TenantId} IS NOT NULL AND {t.IsCurrentGeneration} = 1"
            )}
            {_Unique(
                t,
                t.SystemCurrentKeyIndex,
                $"{t.Function}, {t.BusinessKey}",
                $"{currentKey} AND {t.TenantId} IS NULL AND {t.IsCurrentGeneration} = 1"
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
                {t.Id} TEXT NOT NULL,
                {t.Function} TEXT NOT NULL,
                {t.ContractVersion} TEXT NOT NULL,
                {t.CorrelationId} TEXT NULL,
                {t.CausationId} TEXT NULL,
                {t.Description} TEXT NULL,
                {t.InitIdentifier} TEXT NULL,
                {t.TenantId} TEXT NULL,
                {t.Culture} TEXT NULL,
                {t.UICulture} TEXT NULL,
                {t.CreatedAt} TEXT NOT NULL,
                {t.UpdatedAt} TEXT NOT NULL,
                {t.ChangedAt} TEXT NOT NULL DEFAULT {_Now},
                {t.Expression} TEXT NOT NULL,
                {t.TimeZoneId} TEXT NULL,
                {t.IsPaused} INTEGER NOT NULL DEFAULT 0,
                {t.ScheduleRevision} INTEGER NOT NULL DEFAULT 0,
                {t.ReconciledThrough} TEXT NOT NULL,
                {t.NextDueAt} TEXT NOT NULL,
                {t.EvaluationFingerprint} TEXT NULL,
                {t.FingerprintFailureCount} INTEGER NOT NULL DEFAULT 0,
                {t.FingerprintRetryAfter} TEXT NULL,
                {t.MissedRunGraceSeconds} INTEGER NOT NULL,
                {t.OnMissedRun} TEXT NOT NULL DEFAULT 'Coalesce',
                {t.OnOverlap} TEXT NOT NULL DEFAULT 'Allow',
                {t.Request} BLOB NULL,
                {t.Retries} INTEGER NOT NULL,
                {t.RetryDelays} TEXT NULL,
                {t.OnNodeDeath} TEXT NOT NULL,
                {t.WorkflowTemplate} BLOB NULL,
                {t.WorkflowTemplateHash} TEXT NULL,
                {t.SchedulePolicyName} TEXT NULL,
                {t.SchedulePolicyVersion} INTEGER NOT NULL DEFAULT 0,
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
                {t.Id} TEXT NOT NULL,
                {t.Function} TEXT NOT NULL,
                {t.ContractVersion} TEXT NOT NULL,
                {t.Request} BLOB NULL,
                {t.CorrelationId} TEXT NULL,
                {t.CausationId} TEXT NULL,
                {t.TenantId} TEXT NULL,
                {t.Culture} TEXT NULL,
                {t.UICulture} TEXT NULL,
                {t.TraceParent} TEXT NULL,
                {t.Status} TEXT NOT NULL,
                {t.LeaseGeneration} INTEGER NOT NULL DEFAULT 0,
                {t.LeaseState} INTEGER NOT NULL DEFAULT 0,
                {t.LeaseExpiresAt} TEXT NULL,
                {t.LeaseHolder} TEXT NULL,
                {t.LeaseTakeoverCount} INTEGER NOT NULL DEFAULT 0,
                {t.ScheduledAt} TEXT NOT NULL,
                {t.CronJobId} TEXT NOT NULL,
                {t.ExecutedAt} TEXT NULL,
                {t.OnNodeDeath} TEXT NOT NULL,
                {t.ExceptionMessage} TEXT NULL,
                {t.FailureFingerprint} TEXT NULL,
                {t.SkippedReason} TEXT NULL,
                {t.Disposition} TEXT NOT NULL,
                {t.ElapsedMilliseconds} INTEGER NOT NULL,
                {t.ProgressPercent} REAL NULL,
                {t.ProgressMessage} TEXT NULL,
                {t.ProgressUpdatedAt} TEXT NULL,
                {t.RetryCount} INTEGER NOT NULL,
                {t.RecoveredFrom} TEXT NULL,
                {t.CreatedAt} TEXT NOT NULL,
                {t.UpdatedAt} TEXT NOT NULL,
                {t.ChangedAt} TEXT NOT NULL DEFAULT {_Now},
                {t.WorkflowInstanceId} TEXT NULL,
                {t.IsWorkflowOccurrence} INTEGER NOT NULL DEFAULT 0,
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
                {t.ScopeKey} TEXT NOT NULL,
                {t.Function} TEXT NOT NULL,
                {t.ContractVersion} TEXT NOT NULL,
                {t.IdempotencyKey} TEXT NOT NULL,
                {t.TenantId} TEXT NULL,
                {t.JobId} TEXT NOT NULL,
                {t.ExpiresAt} TEXT NOT NULL,
                {t.CreatedAt} TEXT NOT NULL,
                {t.UpdatedAt} TEXT NOT NULL,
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
                {t.RunId} TEXT NOT NULL,
                {t.Number} INTEGER NOT NULL,
                {t.OwnerId} TEXT NULL,
                {t.StartedAt} TEXT NULL,
                {t.EndedAt} TEXT NULL,
                {t.Outcome} TEXT NULL,
                {t.ExceptionMessage} TEXT NULL,
                {t.FailureFingerprint} TEXT NULL,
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
                {t.Id} TEXT NOT NULL,
                {t.Name} TEXT NOT NULL,
                {t.RootFunction} TEXT NOT NULL,
                {t.Status} TEXT NOT NULL,
                {t.Revision} INTEGER NOT NULL DEFAULT 1,
                {t.EndReason} TEXT NULL,
                {t.DeadlineAt} TEXT NULL,
                {t.CurrentCompensationRound} INTEGER NOT NULL DEFAULT 0,
                {t.TenantId} TEXT NULL,
                {t.CorrelationId} TEXT NULL,
                {t.RetentionSeconds} INTEGER NULL,
                {t.PurgeAfter} TEXT NULL,
                {t.CreatedAt} TEXT NOT NULL,
                {t.CompletedAt} TEXT NULL,
                {t.ChangedAt} TEXT NOT NULL DEFAULT {_Now},
                {t.CronJobId} TEXT NULL,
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
                {t.OwnerKind} TEXT NOT NULL,
                {t.OwnerId} TEXT NOT NULL,
                {t.ValueKind} TEXT NOT NULL,
                {t.Name} TEXT NOT NULL,
                {t.Version} TEXT NOT NULL,
                {t.Payload} BLOB NOT NULL,
                {t.SavedAt} TEXT NOT NULL,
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
                {t.Id} TEXT NOT NULL,
                {t.ScopeKey} TEXT NOT NULL,
                {t.SignalName} TEXT NOT NULL,
                {t.Occurrence} TEXT NOT NULL,
                {t.TenantId} TEXT NULL,
                {t.OwnerJobId} TEXT NULL,
                {t.WorkflowId} TEXT NULL,
                {t.ExpectedVersion} TEXT NULL,
                {t.State} TEXT NOT NULL,
                {t.PayloadVersion} TEXT NULL,
                {t.PayloadDigest} TEXT NULL,
                {t.PendingPayload} BLOB NULL,
                {t.ReceivedAt} TEXT NULL,
                {t.EarlyReplyExpiresAt} TEXT NULL,
                {t.ClosedAt} TEXT NULL,
                {t.WorkflowDeletedAt} TEXT NULL,
                {t.TombstoneExpiresAt} TEXT NULL,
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
                {t.ScopeKey} TEXT NOT NULL,
                {t.SignalName} TEXT NOT NULL,
                {t.Revision} INTEGER NOT NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.ScopeKey}, {t.SignalName})
            );
            """;
    }

    private static string _CompensationDescriptors(JobsRelationalTables tables)
    {
        var t = tables.CompensationDescriptors;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.Id} TEXT NOT NULL,
                {t.WorkflowId} TEXT NOT NULL,
                {t.StepId} TEXT NOT NULL,
                {t.Ordinal} INTEGER NOT NULL,
                {t.IsStatic} INTEGER NOT NULL DEFAULT 0,
                {t.IsArmed} INTEGER NOT NULL DEFAULT 0,
                {t.ArmedAt} TEXT NULL,
                {t.Function} TEXT NOT NULL,
                {t.ContractVersion} TEXT NOT NULL,
                {t.HasExplicitOperationKey} INTEGER NOT NULL DEFAULT 0,
                {t.OperationKey} TEXT NOT NULL,
                {t.Request} BLOB NULL,
                {t.RequestDigest} TEXT NOT NULL,
                {t.RequestPayloadBytes} INTEGER NOT NULL DEFAULT 0,
                {t.Description} TEXT NULL,
                {t.Retries} INTEGER NOT NULL,
                {t.RetryDelays} TEXT NULL,
                {t.Culture} TEXT NULL,
                {t.UICulture} TEXT NULL,
                {t.AttemptTimeoutTicks} INTEGER NOT NULL,
                {t.State} TEXT NOT NULL,
                {t.UndoJobId} TEXT NULL,
                {t.WaivedBy} TEXT NULL,
                {t.WaivedReason} TEXT NULL,
                {t.WaivedAt} TEXT NULL,
                {t.CreatedAt} TEXT NOT NULL,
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
                {t.WorkflowId} TEXT NOT NULL,
                {t.Revision} INTEGER NOT NULL,
                {t.Kind} TEXT NOT NULL,
                {t.Status} TEXT NOT NULL,
                {t.EndReason} TEXT NULL,
                {t.CompensationRound} INTEGER NULL,
                {t.TargetJobId} TEXT NULL,
                {t.Actor} TEXT NULL,
                {t.Reason} TEXT NULL,
                {t.Diagnostics} TEXT NULL,
                {t.OccurredAt} TEXT NOT NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.WorkflowId}, {t.Revision})
            );
            """;
    }

    private static string _SchedulePolicies(JobsRelationalTables tables)
    {
        var t = tables.SchedulePolicies;

        return $"""
            CREATE TABLE IF NOT EXISTS {t.Sql} (
                {t.Name} TEXT NOT NULL,
                {t.Version} INTEGER NOT NULL,
                {t.SeedOwner} TEXT NULL,
                {t.Definition} TEXT NOT NULL,
                {t.CreatedAt} TEXT NOT NULL,
                {t.UpdatedAt} TEXT NOT NULL,
                CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY ({t.Name})
            );
            """;
    }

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
