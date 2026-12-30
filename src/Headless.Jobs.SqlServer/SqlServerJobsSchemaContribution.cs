// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Context;
using Headless.Hosting.Schema;
using Headless.Jobs.Internal;
using Headless.Sql.SqlServer;

namespace Headless.Jobs.SqlServer;

/// <summary>
/// The Jobs feature's schema contribution for SQL Server: the job, cron, workflow, signal, and compensation tables
/// with their indexes, as idempotent steps the Headless schema runner applies.
/// </summary>
internal static class SqlServerJobsSchemaContribution
{
    public const string TablesStepVersion = "1";

    // Ordinal comparison and ordering of key text, matching PostgreSQL's "C" key columns. Never a _UTF8 collation,
    // which would change the byte width the declared lengths and index keys rest on.
    private const string _KeyCollation = "Latin1_General_100_BIN2";

    // A tenant-scoped or system scope key is a two-character prefix followed by the tenant id.
    private const int _ScopeKeyMaxLength = 2 + JobsTenancyOptions.TenantIdMaxLength;

    public static SchemaContribution Create(RelationalJobsOptions providerOptions, JobsStorageOptions storageOptions)
    {
        var dialect = SqlServerDialect.Instance;
        var tables = new JobsRelationalTables(dialect, storageOptions.Schema);
        var schema = storageOptions.Schema;
        var sql = string.Join(
            "\n\n",
            _TimeJobs(tables, schema),
            _CronJobs(tables, schema),
            _CronJobOccurrences(tables, schema),
            _IdempotencyReservations(tables, schema),
            _Attempts(schema, tables.TimeJobAttempts, tables.TimeJobs, tables.TimeJobs.Id),
            _Attempts(
                schema,
                tables.CronJobOccurrenceAttempts,
                tables.CronJobOccurrences,
                tables.CronJobOccurrences.Id
            ),
            _WorkflowInstances(tables, schema),
            _JobValues(tables, schema),
            _SignalKeys(tables, schema),
            _SignalQuotaBuckets(tables, schema),
            _CompensationDescriptors(tables, schema),
            _WorkflowEvents(tables, schema),
            _SchedulePolicies(tables, schema)
        );

        return new SchemaContribution(
            feature: "Jobs",
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => providerOptions.CreateConnection(dialect),
            schema: schema,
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

    private static string _TimeJobs(JobsRelationalTables tables, string schema)
    {
        var t = tables.TimeJobs;
        var idle = $"{t.Status} IN ('Idle', 'Queued')";
        var currentKey = $"{t.BusinessKey} IS NOT NULL";
        string index(string name, string columns, string? filter = null) => _Index(schema, t, name, columns, filter);
        string unique(string name, string columns, string filter) => _Unique(schema, t, name, columns, filter);

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.Id} uniqueidentifier NOT NULL,
                    {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                    {t.CorrelationId} {_Key(CausalScope.IdMaxLength)} NULL,
                    {t.CausationId} nvarchar(max) NULL,
                    {t.Description} nvarchar(max) NULL,
                    {t.InitIdentifier} nvarchar(max) NULL,
                    {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                    {t.Culture} {_Text(JobContract.CultureMaxLength)} NULL,
                    {t.UICulture} {_Text(JobContract.CultureMaxLength)} NULL,
                    {t.CreatedAt} datetimeoffset(7) NOT NULL,
                    {t.UpdatedAt} datetimeoffset(7) NOT NULL,
                    {t.ChangedAt} datetimeoffset(7) NOT NULL {_Default(t, t.ChangedAt, "SYSUTCDATETIME()")},
                    {t.BusinessKey} {_Key(JobKey.MaxLength)} NULL,
                    {t.IntentFingerprint} {_Key(64)} NULL,
                    {t.FingerprintAlgorithm} {_Key(16)} NULL,
                    {t.Generation} bigint NULL,
                    {t.IsCurrentGeneration} bit NULL,
                    {t.TraceParent} {_Text(JobTraceParent.MaxLength)} NULL,
                    {t.Status} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.LeaseGeneration} bigint NOT NULL {_Default(t, t.LeaseGeneration, "0")},
                    {t.LeaseState} smallint NOT NULL {_Default(t, t.LeaseState, "0")},
                    {t.LeaseExpiresAt} datetimeoffset(7) NULL,
                    {t.LeaseHolder} {_Key(JobsColumnLengths.OwnerId)} NULL,
                    {t.LeaseTakeoverCount} int NOT NULL {_Default(t, t.LeaseTakeoverCount, "0")},
                    {t.Request} varbinary(max) NULL,
                    {t.ScheduledAt} datetimeoffset(7) NULL,
                    {t.AuthoredScheduledAt} datetimeoffset(7) NULL,
                    {t.ExecutedAt} datetimeoffset(7) NULL,
                    {t.CancelRequested} bit NOT NULL {_Default(t, t.CancelRequested, "0")},
                    {t.CancelRequestedAt} datetimeoffset(7) NULL,
                    {t.EligibleAt} datetimeoffset(7) NULL,
                    {t.IncompatibleBackoffUntil} datetimeoffset(7) NULL,
                    {t.AttemptStartedAt} datetimeoffset(7) NULL,
                    {t.OnNodeDeath} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.ExceptionMessage} nvarchar(max) NULL,
                    {t.FailureFingerprint} {_Key(JobFailureFingerprints.MaxLength)} NULL,
                    {t.SkippedReason} nvarchar(max) NULL,
                    {t.ElapsedMilliseconds} bigint NOT NULL,
                    {t.ProgressPercent} float NULL,
                    {t.ProgressMessage} {_Text(JobProgress.MessageMaxLength)} NULL,
                    {t.ProgressUpdatedAt} datetimeoffset(7) NULL,
                    {t.Retries} int NOT NULL,
                    {t.RetryCount} int NOT NULL,
                    {t.RetryDelays} nvarchar(max) NULL,
                    {t.ParentId} uniqueidentifier NULL,
                    {t.RunCondition} {_Text(JobsColumnLengths.Enum)} NULL,
                    {t.WorkflowId} uniqueidentifier NULL,
                    {t.JoinId} uniqueidentifier NULL,
                    {t.JoinPolicy} {_Text(JobsColumnLengths.Enum)} NULL,
                    {t.StepName} {_Key(JobContract.NameMaxLength)} NULL,
                    {t.ResultName} {_Key(JobContract.NameMaxLength)} NULL,
                    {t.ResultVersion} {_Key(JobContract.VersionMaxLength)} NULL,
                    {t.DecisionPath} {_Key(JobContract.NameMaxLength)} NULL,
                    {t.DeclaredDecisionPaths} nvarchar(max) NULL,
                    {t.SelectedDecisionPath} {_Key(JobContract.NameMaxLength)} NULL,
                    {t.SignalName} {_Key(JobContract.NameMaxLength)} NULL,
                    {t.SignalVersion} {_Key(JobContract.VersionMaxLength)} NULL,
                    {t.SignalOccurrence} {_Key(JobContract.NameMaxLength)} NULL,
                    {t.WaitTimeoutTicks} bigint NULL,
                    {t.MaxLatenessTicks} bigint NULL,
                    {t.WaitArmedAt} datetimeoffset(7) NULL,
                    {t.HasDirectWaitChild} bit NOT NULL {_Default(t, t.HasDirectWaitChild, "0")},
                    {t.HasStaticCompensation} bit NOT NULL {_Default(t, t.HasStaticCompensation, "0")},
                    {t.CompensationForStepId} uniqueidentifier NULL,
                    {t.CompensationOrdinal} int NULL,
                    {t.CompensationRound} int NULL,
                    {t.CompensationAttemptTimeoutTicks} bigint NULL,
                    {t.RequestedScheduledAt} datetimeoffset(7) NULL,
                    {t.SchedulePolicyName} {_Key(JobContract.NameMaxLength)} NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.Id}),
                    CONSTRAINT {t.Identifier(t.KeyedMetadataCheck)} CHECK (
                        ({t.BusinessKey} IS NULL AND {t.IntentFingerprint} IS NULL AND {t.FingerprintAlgorithm} IS NULL
                            AND {t.Generation} IS NULL AND {t.IsCurrentGeneration} IS NULL)
                        OR ({t.BusinessKey} IS NOT NULL AND {t.BusinessKey} <> '' AND {t.IntentFingerprint} IS NOT NULL
                            AND {t.IntentFingerprint} <> '' AND {t.FingerprintAlgorithm} IS NOT NULL
                            AND {t.FingerprintAlgorithm} <> '' AND {t.Generation} IS NOT NULL AND {t.Generation} > 0
                            AND {t.IsCurrentGeneration} IS NOT NULL AND {t.ParentId} IS NULL
                            AND {t.RunCondition} IS NULL AND {t.WorkflowId} IS NULL)
                    ),
                    CONSTRAINT {t.Identifier(t.ParentForeignKey)} FOREIGN KEY ({t.ParentId})
                        REFERENCES {t.Sql} ({t.Id}) ON DELETE NO ACTION
                );

            {index(t.ParentIdIndex, t.ParentId)}
            {index(t.ScheduledAtIndex, $"{t.ScheduledAt}, {t.Id}")}
            {index(t.FunctionIndex, $"{t.Function}, {t.Id}")}
            {index(t.CorrelationIdIndex, t.CorrelationId)}
            {index(t.ChangedAtIndex, $"{t.ChangedAt}, {t.Id}")}
            {index(t.ClaimableIndex, $"{t.ScheduledAt}, {t.Id}", idle)}
            {index(t.JoinIdIndex, t.JoinId, $"{t.JoinId} IS NOT NULL")}
            {index(t.WorkflowIdIndex, t.WorkflowId, $"{t.WorkflowId} IS NOT NULL")}
            {index(
                t.WorkflowResultNameIndex,
                $"{t.WorkflowId}, {t.ResultName}",
                $"{t.WorkflowId} IS NOT NULL AND {t.ResultName} IS NOT NULL"
            )}
            {index(t.IdleChildrenIndex, t.ParentId, $"{t.Status} = 'Idle' AND {t.ParentId} IS NOT NULL")}
            {unique(
                t.CompensationStepIndex,
                $"{t.CompensationForStepId}, {t.CompensationOrdinal}",
                $"{t.CompensationForStepId} IS NOT NULL"
            )}
            {index(
                t.DispatchGraceIndex,
                $"{t.EligibleAt}, {t.Id}",
                $"{t.WorkflowId} IS NOT NULL AND {t.EligibleAt} IS NOT NULL AND {idle}"
            )}
            {index(
                t.RetentionIndex,
                $"{t.Status}, {t.ExecutedAt}, {t.Id}",
                $"{t.ExecutedAt} IS NOT NULL AND {t.ParentId} IS NULL AND {t.WorkflowId} IS NULL AND {t.BusinessKey} IS NULL"
            )}
            {index(t.StatusScheduledAtIndex, $"{t.Status}, {t.ScheduledAt}", $"{t.Status} <> 'Succeeded'")}
            {index(
                t.FailureGroupIndex,
                $"{t.Function}, {t.FailureFingerprint}, {t.Status}",
                $"{t.FailureFingerprint} IS NOT NULL"
            )}
            {unique(
                t.TenantKeyGenerationIndex,
                $"{t.TenantId}, {t.Function}, {t.BusinessKey}, {t.Generation}",
                $"{currentKey} AND {t.TenantId} IS NOT NULL"
            )}
            {unique(
                t.SystemKeyGenerationIndex,
                $"{t.Function}, {t.BusinessKey}, {t.Generation}",
                $"{currentKey} AND {t.TenantId} IS NULL"
            )}
            {unique(
                t.TenantCurrentKeyIndex,
                $"{t.TenantId}, {t.Function}, {t.BusinessKey}",
                $"{currentKey} AND {t.TenantId} IS NOT NULL AND {t.IsCurrentGeneration} = 1"
            )}
            {unique(
                t.SystemCurrentKeyIndex,
                $"{t.Function}, {t.BusinessKey}",
                $"{currentKey} AND {t.TenantId} IS NULL AND {t.IsCurrentGeneration} = 1"
            )}
            {index(t.ActiveLeaseIndex, t.Status, $"{t.LeaseState} = 1")}
            {index(t.TenantIdIndex, $"{t.TenantId}, {t.ScheduledAt}, {t.Id}", $"{t.TenantId} IS NOT NULL")}
            {index(t.PayloadIndex, t.Id, $"{t.Request} IS NOT NULL")}
            """;
    }

    private static string _CronJobs(JobsRelationalTables tables, string schema)
    {
        var t = tables.CronJobs;
        string index(string name, string columns) => _Index(schema, t, name, columns);

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.Id} uniqueidentifier NOT NULL,
                    {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                    {t.CorrelationId} {_Key(CausalScope.IdMaxLength)} NULL,
                    {t.CausationId} nvarchar(max) NULL,
                    {t.Description} nvarchar(max) NULL,
                    {t.InitIdentifier} nvarchar(max) NULL,
                    {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                    {t.Culture} {_Text(JobContract.CultureMaxLength)} NULL,
                    {t.UICulture} {_Text(JobContract.CultureMaxLength)} NULL,
                    {t.CreatedAt} datetimeoffset(7) NOT NULL,
                    {t.UpdatedAt} datetimeoffset(7) NOT NULL,
                    {t.ChangedAt} datetimeoffset(7) NOT NULL {_Default(t, t.ChangedAt, "SYSUTCDATETIME()")},
                    {t.Expression} nvarchar(450) NOT NULL,
                    {t.TimeZoneId} {_Text(128)} NULL,
                    {t.IsPaused} bit NOT NULL {_Default(t, t.IsPaused, "0")},
                    {t.ScheduleRevision} bigint NOT NULL {_Default(t, t.ScheduleRevision, "0")},
                    {t.ReconciledThrough} datetimeoffset(7) NOT NULL,
                    {t.NextDueAt} datetimeoffset(7) NOT NULL,
                    {t.EvaluationFingerprint} {_Key(128)} NULL,
                    {t.FingerprintFailureCount} int NOT NULL {_Default(t, t.FingerprintFailureCount, "0")},
                    {t.FingerprintRetryAfter} datetimeoffset(7) NULL,
                    {t.MissedRunGraceSeconds} int NOT NULL,
                    {t.OnMissedRun} {_Text(JobsColumnLengths.Enum)} NOT NULL {_Default(
                t,
                t.OnMissedRun,
                "N'Coalesce'"
            )},
                    {t.OnOverlap} {_Text(JobsColumnLengths.Enum)} NOT NULL {_Default(t, t.OnOverlap, "N'Allow'")},
                    {t.Request} varbinary(max) NULL,
                    {t.Retries} int NOT NULL,
                    {t.RetryDelays} nvarchar(max) NULL,
                    {t.OnNodeDeath} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.WorkflowTemplate} varbinary(max) NULL,
                    {t.WorkflowTemplateHash} {_Text(64)} NULL,
                    {t.SchedulePolicyName} {_Key(JobContract.NameMaxLength)} NULL,
                    {t.SchedulePolicyVersion} bigint NOT NULL DEFAULT 0,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.Id})
                );

            {index(t.NextDueIndex, $"{t.IsPaused}, {t.NextDueAt}")}
            {index(t.EvaluationFingerprintIndex, t.EvaluationFingerprint)}
            {index(t.FingerprintRetryIndex, $"{t.FingerprintRetryAfter}, {t.Id}")}
            {index(t.ExpressionIndex, t.Expression)}
            {index(t.FunctionExpressionIndex, $"{t.Function}, {t.Expression}")}
            {index(t.ChangedAtIndex, $"{t.ChangedAt}, {t.Id}")}
            """;
    }

    private static string _CronJobOccurrences(JobsRelationalTables tables, string schema)
    {
        var t = tables.CronJobOccurrences;
        var cron = tables.CronJobs;
        string index(string name, string columns, string? filter = null) => _Index(schema, t, name, columns, filter);

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.Id} uniqueidentifier NOT NULL,
                    {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                    {t.Request} varbinary(max) NULL,
                    {t.CorrelationId} {_Key(CausalScope.IdMaxLength)} NULL,
                    {t.CausationId} nvarchar(max) NULL,
                    {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                    {t.Culture} {_Text(JobContract.CultureMaxLength)} NULL,
                    {t.UICulture} {_Text(JobContract.CultureMaxLength)} NULL,
                    {t.TraceParent} {_Text(JobTraceParent.MaxLength)} NULL,
                    {t.Status} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.LeaseGeneration} bigint NOT NULL {_Default(t, t.LeaseGeneration, "0")},
                    {t.LeaseState} smallint NOT NULL {_Default(t, t.LeaseState, "0")},
                    {t.LeaseExpiresAt} datetimeoffset(7) NULL,
                    {t.LeaseHolder} {_Key(JobsColumnLengths.OwnerId)} NULL,
                    {t.LeaseTakeoverCount} int NOT NULL {_Default(t, t.LeaseTakeoverCount, "0")},
                    {t.ScheduledAt} datetimeoffset(7) NOT NULL,
                    {t.CronJobId} uniqueidentifier NOT NULL,
                    {t.ExecutedAt} datetimeoffset(7) NULL,
                    {t.OnNodeDeath} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.ExceptionMessage} nvarchar(max) NULL,
                    {t.FailureFingerprint} {_Key(JobFailureFingerprints.MaxLength)} NULL,
                    {t.SkippedReason} nvarchar(max) NULL,
                    {t.Disposition} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.ElapsedMilliseconds} bigint NOT NULL,
                    {t.ProgressPercent} float NULL,
                    {t.ProgressMessage} {_Text(JobProgress.MessageMaxLength)} NULL,
                    {t.ProgressUpdatedAt} datetimeoffset(7) NULL,
                    {t.RetryCount} int NOT NULL,
                    {t.RecoveredFrom} datetimeoffset(7) NULL,
                    {t.CreatedAt} datetimeoffset(7) NOT NULL,
                    {t.UpdatedAt} datetimeoffset(7) NOT NULL,
                    {t.ChangedAt} datetimeoffset(7) NOT NULL {_Default(t, t.ChangedAt, "SYSUTCDATETIME()")},
                    {t.WorkflowInstanceId} uniqueidentifier NULL,
                    {t.IsWorkflowOccurrence} bit NOT NULL {_Default(t, t.IsWorkflowOccurrence, "0")},
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.Id}),
                    CONSTRAINT {t.Identifier(t.CronJobForeignKey)} FOREIGN KEY ({t.CronJobId})
                        REFERENCES {cron.Sql} ({cron.Id}) ON DELETE CASCADE
                );

            {index(
                t.CronJobScheduledAtIndex,
                $"{t.CronJobId}, {t.ScheduledAt} DESC, {t.Id} DESC, {t.Status}, {t.ExecutedAt}, {t.WorkflowInstanceId}"
            )}
            {index(t.ScheduledAtIndex, $"{t.ScheduledAt}, {t.Id}, {t.Status}")}
            {index(t.ClaimableIndex, $"{t.ScheduledAt}, {t.Id}", $"{t.Status} IN ('Idle', 'Queued')")}
            {_Unique(
                schema,
                t,
                t.LiveInstantIndex,
                $"{t.CronJobId}, {t.ScheduledAt}",
                $"{t.Status} IN ('Idle', 'Queued', 'InProgress')"
            )}
            {index(t.RetentionIndex, $"{t.Status}, {t.ExecutedAt}, {t.Id}", $"{t.ExecutedAt} IS NOT NULL")}
            {index(t.StatusScheduledAtIndex, $"{t.Status}, {t.ScheduledAt}", $"{t.Status} <> 'Succeeded'")}
            {index(
                t.FailureGroupIndex,
                $"{t.Function}, {t.FailureFingerprint}, {t.Status}",
                $"{t.FailureFingerprint} IS NOT NULL"
            )}
            {index(t.FunctionIndex, $"{t.Function}, {t.Id}")}
            {index(t.CorrelationIdIndex, t.CorrelationId)}
            {index(t.ChangedAtIndex, $"{t.ChangedAt}, {t.Id}")}
            {index(t.ActiveLeaseIndex, t.Status, $"{t.LeaseState} = 1")}
            {index(t.TenantIdIndex, $"{t.TenantId}, {t.ScheduledAt}, {t.Id}", $"{t.TenantId} IS NOT NULL")}
            """;
    }

    private static string _IdempotencyReservations(JobsRelationalTables tables, string schema)
    {
        var t = tables.IdempotencyReservations;

        // Nonclustered: the widest key is 1,404 bytes, past the 900 a clustered key allows and within the 1,700 of a
        // nonclustered one. A clustered key would accept the table and then reject long keys on insert.
        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.ScopeKey} {_Key(_ScopeKeyMaxLength)} NOT NULL,
                    {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                    {t.IdempotencyKey} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                    {t.JobId} uniqueidentifier NOT NULL,
                    {t.ExpiresAt} datetimeoffset(7) NOT NULL,
                    {t.CreatedAt} datetimeoffset(7) NOT NULL,
                    {t.UpdatedAt} datetimeoffset(7) NOT NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)}
                        PRIMARY KEY NONCLUSTERED ({t.ScopeKey}, {t.Function}, {t.ContractVersion}, {t.IdempotencyKey})
                );

            {_Index(schema, t, t.ExpiresAtIndex, t.ExpiresAt)}
            """;
    }

    private static string _Attempts(string schema, JobAttemptsTable t, JobsTable runs, string runId)
    {
        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.RunId} uniqueidentifier NOT NULL,
                    {t.Number} int NOT NULL,
                    {t.OwnerId} nvarchar(max) NULL,
                    {t.StartedAt} datetimeoffset(7) NULL,
                    {t.EndedAt} datetimeoffset(7) NULL,
                    {t.Outcome} {_Text(JobsColumnLengths.Enum)} NULL,
                    {t.ExceptionMessage} nvarchar(max) NULL,
                    {t.FailureFingerprint} {_Key(JobFailureFingerprints.MaxLength)} NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.RunId}, {t.Number}),
                    CONSTRAINT {t.Identifier(t.RunForeignKey)} FOREIGN KEY ({t.RunId})
                        REFERENCES {runs.Sql} ({runId}) ON DELETE CASCADE
                );

            {_Index(schema, t, t.StartedAtIndex, $"{t.StartedAt}, {t.RunId}", $"{t.StartedAt} IS NOT NULL")}
            """;
    }

    private static string _WorkflowInstances(JobsRelationalTables tables, string schema)
    {
        var t = tables.WorkflowInstances;

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.Id} uniqueidentifier NOT NULL,
                    {t.Name} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.RootFunction} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.Status} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.Revision} bigint NOT NULL {_Default(t, t.Revision, "1")},
                    {t.EndReason} {_Text(JobsColumnLengths.Enum)} NULL,
                    {t.DeadlineAt} datetimeoffset(7) NULL,
                    {t.CurrentCompensationRound} int NOT NULL {_Default(t, t.CurrentCompensationRound, "0")},
                    {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                    {t.CorrelationId} {_Key(CausalScope.IdMaxLength)} NULL,
                    {t.RetentionSeconds} int NULL,
                    {t.PurgeAfter} datetimeoffset(7) NULL,
                    {t.CreatedAt} datetimeoffset(7) NOT NULL,
                    {t.CompletedAt} datetimeoffset(7) NULL,
                    {t.ChangedAt} datetimeoffset(7) NOT NULL {_Default(t, t.ChangedAt, "SYSUTCDATETIME()")},
                    {t.CronJobId} uniqueidentifier NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.Id})
                );

            {_Index(schema, t, t.StatusIndex, $"{t.Status}, {t.CreatedAt}")}
            {_Index(schema, t, t.CronJobIdIndex, $"{t.CronJobId}, {t.Status}")}
            {_Index(
                schema,
                t,
                t.DeadlineIndex,
                $"{t.DeadlineAt}, {t.Id}",
                $"{t.Status} = 'Running' AND {t.EndReason} IS NULL AND {t.DeadlineAt} IS NOT NULL",
                include: t.EndReason
            )}
            {_Index(
                schema,
                t,
                t.PurgeAfterIndex,
                $"{t.PurgeAfter}, {t.Id}",
                $"{t.PurgeAfter} IS NOT NULL AND {t.Status} IN ('Succeeded', 'Failed', 'Cancelled', 'Compensated', 'Resolved', 'Skipped')"
            )}
            {_Index(schema, t, t.ChangedAtIndex, $"{t.ChangedAt}, {t.Id}")}
            """;
    }

    private static string _JobValues(JobsRelationalTables tables, string schema)
    {
        var t = tables.JobValues;

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.OwnerKind} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.OwnerId} uniqueidentifier NOT NULL,
                    {t.ValueKind} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.Name} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.Version} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                    {t.Payload} varbinary(max) NOT NULL,
                    {t.SavedAt} datetimeoffset(7) NOT NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)}
                        PRIMARY KEY CLUSTERED ({t.OwnerKind}, {t.OwnerId}, {t.ValueKind}, {t.Name})
                );
            """;
    }

    private static string _SignalKeys(JobsRelationalTables tables, string schema)
    {
        var t = tables.SignalKeys;
        var unmatched = $"{t.State} = 'Unmatched' AND {t.OwnerJobId} IS NULL";
        string index(string name, string columns, string filter) => _Index(schema, t, name, columns, filter);

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.Id} uniqueidentifier NOT NULL,
                    {t.ScopeKey} {_Key(_ScopeKeyMaxLength)} NOT NULL,
                    {t.SignalName} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.Occurrence} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.TenantId} {_Key(JobsTenancyOptions.TenantIdMaxLength)} NULL,
                    {t.OwnerJobId} uniqueidentifier NULL,
                    {t.WorkflowId} uniqueidentifier NULL,
                    {t.ExpectedVersion} {_Key(JobContract.VersionMaxLength)} NULL,
                    {t.State} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.PayloadVersion} {_Key(JobContract.VersionMaxLength)} NULL,
                    {t.PayloadDigest} {_Key(64)} NULL,
                    {t.PendingPayload} varbinary(max) NULL,
                    {t.ReceivedAt} datetimeoffset(7) NULL,
                    {t.EarlyReplyExpiresAt} datetimeoffset(7) NULL,
                    {t.ClosedAt} datetimeoffset(7) NULL,
                    {t.WorkflowDeletedAt} datetimeoffset(7) NULL,
                    {t.TombstoneExpiresAt} datetimeoffset(7) NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.Id})
                );

            {_Unique(schema, t, t.KeyIndex, $"{t.ScopeKey}, {t.SignalName}, {t.Occurrence}")}
            {index(t.OwnerJobIdIndex, t.OwnerJobId, $"{t.OwnerJobId} IS NOT NULL")}
            {index(t.PendingPayloadIndex, t.Id, $"{t.PendingPayload} IS NOT NULL")}
            {index(t.WorkflowIdIndex, t.WorkflowId, $"{t.WorkflowId} IS NOT NULL")}
            {index(t.UnmatchedIndex, $"{t.ScopeKey}, {t.SignalName}, {t.EarlyReplyExpiresAt}", unmatched)}
            {index(
                t.UnmatchedReceivedAtIndex,
                $"{t.ReceivedAt}, {t.ScopeKey}, {t.SignalName}, {t.Occurrence}",
                unmatched
            )}
            {index(
                t.EarlyReplyExpiresAtIndex,
                t.EarlyReplyExpiresAt,
                $"{unmatched} AND {t.EarlyReplyExpiresAt} IS NOT NULL"
            )}
            {index(
                t.TombstoneExpiresAtIndex,
                t.TombstoneExpiresAt,
                $"{t.OwnerJobId} IS NULL AND {t.TombstoneExpiresAt} IS NOT NULL"
            )}
            """;
    }

    private static string _SignalQuotaBuckets(JobsRelationalTables tables, string schema)
    {
        var t = tables.SignalQuotaBuckets;

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.ScopeKey} {_Key(_ScopeKeyMaxLength)} NOT NULL,
                    {t.SignalName} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.Revision} bigint NOT NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.ScopeKey}, {t.SignalName})
                );
            """;
    }

    private static string _CompensationDescriptors(JobsRelationalTables tables, string schema)
    {
        var t = tables.CompensationDescriptors;

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.Id} uniqueidentifier NOT NULL,
                    {t.WorkflowId} uniqueidentifier NOT NULL,
                    {t.StepId} uniqueidentifier NOT NULL,
                    {t.Ordinal} int NOT NULL,
                    {t.IsStatic} bit NOT NULL {_Default(t, t.IsStatic, "0")},
                    {t.IsArmed} bit NOT NULL {_Default(t, t.IsArmed, "0")},
                    {t.ArmedAt} datetimeoffset(7) NULL,
                    {t.Function} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.ContractVersion} {_Key(JobContract.VersionMaxLength)} NOT NULL,
                    {t.HasExplicitOperationKey} bit NOT NULL {_Default(t, t.HasExplicitOperationKey, "0")},
                    {t.OperationKey} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.Request} varbinary(max) NULL,
                    {t.RequestDigest} {_Key(64)} NOT NULL,
                    {t.RequestPayloadBytes} int NOT NULL {_Default(t, t.RequestPayloadBytes, "0")},
                    {t.Description} nvarchar(max) NULL,
                    {t.Retries} int NOT NULL,
                    {t.RetryDelays} nvarchar(max) NULL,
                    {t.Culture} {_Text(JobContract.CultureMaxLength)} NULL,
                    {t.UICulture} {_Text(JobContract.CultureMaxLength)} NULL,
                    {t.AttemptTimeoutTicks} bigint NOT NULL,
                    {t.State} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.UndoJobId} uniqueidentifier NULL,
                    {t.WaivedBy} {_Text(JobWorkflowRepair.ActorMaxLength)} NULL,
                    {t.WaivedReason} {_Text(JobWorkflowRepair.ReasonMaxLength)} NULL,
                    {t.WaivedAt} datetimeoffset(7) NULL,
                    {t.CreatedAt} datetimeoffset(7) NOT NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.Id})
                );

            {_Unique(schema, t, t.StepOrdinalIndex, $"{t.StepId}, {t.Ordinal}")}
            {_Unique(
                schema,
                t,
                t.IdentityIndex,
                $"{t.StepId}, {t.Function}, {t.HasExplicitOperationKey}, {t.OperationKey}"
            )}
            {_Index(schema, t, t.WorkflowStepIndex, $"{t.WorkflowId}, {t.StepId}, {t.Ordinal}")}
            {_Index(schema, t, t.UndoJobIdIndex, t.UndoJobId, $"{t.UndoJobId} IS NOT NULL")}
            {_Index(schema, t, t.PayloadIndex, t.StepId, $"{t.Request} IS NOT NULL")}
            """;
    }

    private static string _WorkflowEvents(JobsRelationalTables tables, string schema)
    {
        var t = tables.WorkflowEvents;

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.WorkflowId} uniqueidentifier NOT NULL,
                    {t.Revision} bigint NOT NULL,
                    {t.Kind} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.Status} {_Text(JobsColumnLengths.Enum)} NOT NULL,
                    {t.EndReason} {_Text(JobsColumnLengths.Enum)} NULL,
                    {t.CompensationRound} int NULL,
                    {t.TargetJobId} uniqueidentifier NULL,
                    {t.Actor} {_Key(JobWorkflowRepair.ActorMaxLength)} NULL,
                    {t.Reason} {_Text(JobWorkflowRepair.ReasonMaxLength)} NULL,
                    {t.Diagnostics} {_Text(JobWorkflowEventEntity.DiagnosticsMaxLength)} NULL,
                    {t.OccurredAt} datetimeoffset(7) NOT NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.WorkflowId}, {t.Revision})
                );
            """;
    }

    private static string _SchedulePolicies(JobsRelationalTables tables, string schema)
    {
        var t = tables.SchedulePolicies;

        return $"""
            IF OBJECT_ID(N'{schema}.{t.TableName}', N'U') IS NULL
                CREATE TABLE {t.Sql} (
                    {t.Name} {_Key(JobContract.NameMaxLength)} NOT NULL,
                    {t.Version} bigint NOT NULL,
                    {t.SeedOwner} nvarchar(max) NULL,
                    {t.Definition} nvarchar(max) NOT NULL,
                    {t.CreatedAt} datetimeoffset(7) NOT NULL,
                    {t.UpdatedAt} datetimeoffset(7) NOT NULL,
                    CONSTRAINT {t.Identifier(t.PrimaryKey)} PRIMARY KEY CLUSTERED ({t.Name})
                );
            """;
    }

    private static string _Text(int length) => string.Create(CultureInfo.InvariantCulture, $"nvarchar({length})");

    private static string _Key(int length) => $"{_Text(length)} COLLATE {_KeyCollation}";

    // A named default can be dropped or changed by a later step without looking its generated name up.
    private static string _Default(JobsTable table, string quotedColumn, string value)
    {
        return $"CONSTRAINT [DF_{table.TableName}_{quotedColumn.Trim('[', ']')}] DEFAULT {value}";
    }

    private static string _Index(
        string schema,
        JobsTable table,
        string name,
        string columns,
        string? filter = null,
        string? include = null
    )
    {
        return _CreateIndex("NONCLUSTERED INDEX", schema, table, name, columns, filter, include);
    }

    private static string _Unique(string schema, JobsTable table, string name, string columns, string? filter = null)
    {
        return _CreateIndex("UNIQUE NONCLUSTERED INDEX", schema, table, name, columns, filter, include: null);
    }

    private static string _CreateIndex(
        string kind,
        string schema,
        JobsTable table,
        string name,
        string columns,
        string? filter,
        string? include
    )
    {
        var included = include is null ? "" : $" INCLUDE ({include})";
        var where = filter is null ? "" : $" WHERE {filter}";

        return $"""
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE name = N'{name}' AND object_id = OBJECT_ID(N'{schema}.{table.TableName}')
            )
                CREATE {kind} {table.Identifier(name)} ON {table.Sql} ({columns}){included}{where};
            """;
    }
}
