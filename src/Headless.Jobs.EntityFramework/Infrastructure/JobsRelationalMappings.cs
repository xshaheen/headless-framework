// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Jobs.Infrastructure;

#pragma warning disable MA0048 // A topic file: its types are peers with no main type, so the file is named for the topic.
// Only the columns the native claim strategies actually name in raw SQL belong here. The schedule-position columns
// are deliberately absent: the advance goes through EF's ExecuteUpdate, not this helper, and resolving a column here
// costs an EF metadata lookup on every cron claim batch. Add one back when a native-SQL consumer needs it.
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
        var entityType = typeof(TCronJob);
        var entity = dbContext.Model.FindEntityType(entityType)
            ?? throw new InvalidOperationException($"{entityType.Name} is not mapped by the Jobs DbContext.");
        var tableName = entity.GetTableName()
            ?? throw new InvalidOperationException($"{entityType.Name} is not mapped to a relational table.");
        var store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var sql = dbContext.GetService<ISqlGenerationHelper>();

        string Column(string propertyName)
        {
            var property = entity.FindProperty(propertyName)
                ?? throw new InvalidOperationException($"{entityType.Name}.{propertyName} is not mapped.");
            var column = property.GetColumnName(store)
                ?? throw new InvalidOperationException($"{entityType.Name}.{propertyName} has no column mapping.");
            return sql.DelimitIdentifier(column);
        }

        return new CronDefinitionRelationalMapping(
            sql.DelimitIdentifier(tableName, entity.GetSchema()),
            Column(nameof(CronJobEntity.Id)),
            Column(nameof(CronJobEntity.IsPaused)),
            Column(nameof(CronJobEntity.ScheduleRevision)),
            Column(nameof(CronJobEntity.Function))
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
        var entityType = typeof(CronJobOccurrenceEntity<TCronJob>);
        var entity = dbContext.Model.FindEntityType(entityType)
            ?? throw new InvalidOperationException($"{entityType.Name} is not mapped by the Jobs DbContext.");
        var tableName = entity.GetTableName()
            ?? throw new InvalidOperationException($"{entityType.Name} is not mapped to a relational table.");
        var store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var sql = dbContext.GetService<ISqlGenerationHelper>();

        string Column(string propertyName)
        {
            var property = entity.FindProperty(propertyName)
                ?? throw new InvalidOperationException($"{entityType.Name}.{propertyName} is not mapped.");
            var column = property.GetColumnName(store)
                ?? throw new InvalidOperationException($"{entityType.Name}.{propertyName} has no column mapping.");
            return sql.DelimitIdentifier(column);
        }

        return new CronOccurrenceRelationalMapping(
            sql.DelimitIdentifier(tableName, entity.GetSchema()),
            Column(nameof(CronJobOccurrenceEntity<>.Id)),
            Column(nameof(CronJobOccurrenceEntity<>.Status)),
            Column(nameof(CronJobOccurrenceEntity<>.ExecutionTime)),
            Column(nameof(CronJobOccurrenceEntity<>.CronJobId)),
            JobsLeaseColumns.Create(entity, store, sql),
            Column(nameof(CronJobOccurrenceEntity<>.OnNodeDeath)),
            Column(nameof(CronJobOccurrenceEntity<>.ElapsedTime)),
            Column(nameof(CronJobOccurrenceEntity<>.RetryCount)),
            Column(nameof(CronJobOccurrenceEntity<>.CreatedAt)),
            Column(nameof(CronJobOccurrenceEntity<>.UpdatedAt)),
            // The native claim RETURNs/OUTPUTs this so a claimed row carries its recovery stamp out of the store
            // rather than trusting the caller to have supplied it.
            Column(nameof(CronJobOccurrenceEntity<>.RecoveredFromUtc)),
            Column(nameof(CronJobOccurrenceEntity<>.Disposition)),
            Column(nameof(CronJobOccurrenceEntity<>.Function)),
            Column(nameof(CronJobOccurrenceEntity<>.ContractVersion)),
            Column(nameof(CronJobOccurrenceEntity<>.Request)),
            Column(nameof(CronJobOccurrenceEntity<>.CorrelationId)),
            Column(nameof(CronJobOccurrenceEntity<>.CausationId)),
            Column(nameof(CronJobOccurrenceEntity<>.Culture)),
            Column(nameof(CronJobOccurrenceEntity<>.UICulture)),
            // Every native claim stamps the change marker beside the claim, so a change read on any node sees it.
            Column(nameof(CronJobOccurrenceEntity<>.ChangedAt))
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
        var entityType = typeof(TTimeJob);
        var entity = dbContext.Model.FindEntityType(entityType)
            ?? throw new InvalidOperationException($"{entityType.Name} is not mapped by the Jobs DbContext.");
        var tableName = entity.GetTableName()
            ?? throw new InvalidOperationException($"{entityType.Name} is not mapped to a relational table.");
        var store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var sql = dbContext.GetService<ISqlGenerationHelper>();

        string Column(string propertyName)
        {
            var property = entity.FindProperty(propertyName)
                ?? throw new InvalidOperationException($"{entityType.Name}.{propertyName} is not mapped.");
            var column = property.GetColumnName(store)
                ?? throw new InvalidOperationException($"{entityType.Name}.{propertyName} has no column mapping.");
            return sql.DelimitIdentifier(column);
        }

        var statusColumn = Column(nameof(TimeJobEntity.Status));
        return new TimeJobRelationalMapping(
            sql.DelimitIdentifier(tableName, entity.GetSchema()),
            Column(nameof(TimeJobEntity.Id)),
            JobsIndexNames.PrimaryKey(entity, store, sql),
            JobsIndexNames.Claimable(entity, statusColumn, store, sql),
            statusColumn,
            JobsLeaseColumns.Create(entity, store, sql),
            Column(nameof(TimeJobEntity.OnNodeDeath)),
            Column(nameof(TimeJobEntity.UpdatedAt)),
            Column(nameof(TimeJobEntity.ExecutionTime)),
            Column(nameof(TimeJobEntity.AuthoredExecutionTime)),
            Column(nameof(TimeJobEntity.ParentId)),
            JobsIndexNames.SingleColumn(entity, nameof(TimeJobEntity.ParentId), store, sql),
            Column(nameof(TimeJobEntity.RunCondition)),
            Column(nameof(TimeJobEntity.DecisionPath)),
            Column(nameof(TimeJobEntity.SelectedDecisionPath)),
            Column(nameof(TimeJobEntity.Function)),
            Column(nameof(TimeJobEntity.ChangedAt)),
            Column(nameof(TimeJobEntity.JoinId)),
            Column(nameof(TimeJobEntity.JoinPolicy)),
            JobsIndexNames.SingleColumn(entity, nameof(TimeJobEntity.JoinId), store, sql),
            Column(nameof(TimeJobEntity.WorkflowId)),
            JobsIndexNames.SingleColumn(entity, nameof(TimeJobEntity.WorkflowId), store, sql),
            Column(nameof(TimeJobEntity.CancelRequested)),
            Column(nameof(TimeJobEntity.CancelRequestedAt)),
            Column(nameof(TimeJobEntity.EligibleAt)),
            Column(nameof(TimeJobEntity.IncompatibleBackoffUntil)),
            Column(nameof(TimeJobEntity.AttemptStartedAt)),
            Column(nameof(TimeJobEntity.CompensationForStepId)),
            Column(nameof(TimeJobEntity.CompensationAttemptTimeoutTicks)),
            Column(nameof(TimeJobEntity.RetryCount)),
            Column(nameof(TimeJobEntity.SkippedReason)),
            Column(nameof(TimeJobEntity.FailureFingerprint)),
            Column(nameof(TimeJobEntity.WaitArmedAt))
        );
    }
}

/// <summary>The delimited index names a dialect pins its lookups to.</summary>
internal static class JobsIndexNames
{
    /// <summary>The primary key's index, or <see langword="null"/> when the key has no name in the store.</summary>
    public static string? PrimaryKey(IEntityType entity, StoreObjectIdentifier store, ISqlGenerationHelper sql)
    {
        return entity.FindPrimaryKey()?.GetName(store) is { } name ? sql.DelimitIdentifier(name) : null;
    }

    /// <summary>
    /// The unnamed index on <paramref name="propertyName"/> alone, or <see langword="null"/> when the model has none, so
    /// the lookup runs unhinted rather than naming an index the database does not have.
    /// </summary>
    /// <remarks>
    /// <c>ParentId</c> also has a named index over the idle rows, which a lookup that passes the status as a parameter
    /// cannot use.
    /// </remarks>
    public static string? SingleColumn(
        IEntityType entity,
        string propertyName,
        StoreObjectIdentifier store,
        ISqlGenerationHelper sql
    )
    {
        return
            entity.FindProperty(propertyName) is { } property
            && entity.FindIndex(property)?.GetDatabaseName(store) is { } name
            ? sql.DelimitIdentifier(name)
            : null;
    }

    /// <summary>
    /// The filtered <c>(ExecutionTime, Id)</c> claimable index over <c>Idle</c> and <c>Queued</c> rows, or
    /// <see langword="null"/> when the model omits it.
    /// </summary>
    public static string? Claimable(
        IEntityType entity,
        string delimitedStatusColumn,
        StoreObjectIdentifier store,
        ISqlGenerationHelper sql
    )
    {
        var executionTime = entity.FindProperty(nameof(TimeJobEntity.ExecutionTime));
        var id = entity.FindProperty(nameof(TimeJobEntity.Id));
        var expectedFilter = $"{delimitedStatusColumn} IN ('{nameof(JobStatus.Idle)}', '{nameof(JobStatus.Queued)}')";
        foreach (var index in entity.GetIndexes())
        {
            if (
                index.Properties.Count == 2
                && index.Properties[0] == executionTime
                && index.Properties[1] == id
                && string.Equals(index.GetFilter(), expectedFilter, StringComparison.Ordinal)
                && index.GetDatabaseName(store) is { } name
            )
            {
                return sql.DelimitIdentifier(name);
            }
        }

        return null;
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
        return dbContext.Model.FindEntityType(typeof(JobWorkflowInstanceEntity)) is null ? null : Create(dbContext);
    }

    public static WorkflowInstanceRelationalMapping Create(DbContext dbContext)
    {
        var entity = dbContext.Model.FindEntityType(typeof(JobWorkflowInstanceEntity))
            ?? throw new InvalidOperationException(
                $"{nameof(JobWorkflowInstanceEntity)} is not mapped by the Jobs DbContext."
            );
        var tableName = entity.GetTableName()
            ?? throw new InvalidOperationException(
                $"{nameof(JobWorkflowInstanceEntity)} is not mapped to a relational table."
            );
        var store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var sql = dbContext.GetService<ISqlGenerationHelper>();

        string Column(string propertyName)
        {
            var property = entity.FindProperty(propertyName)
                ?? throw new InvalidOperationException(
                    $"{nameof(JobWorkflowInstanceEntity)}.{propertyName} is not mapped."
                );
            var column = property.GetColumnName(store)
                ?? throw new InvalidOperationException(
                    $"{nameof(JobWorkflowInstanceEntity)}.{propertyName} has no column mapping."
                );
            return sql.DelimitIdentifier(column);
        }

        string? deadlineAtIndex = null;
        foreach (var index in entity.GetIndexes())
        {
            if (
                index.Properties.Count == 2
                && string.Equals(
                    index.Properties[0].Name,
                    nameof(JobWorkflowInstanceEntity.DeadlineAt),
                    StringComparison.Ordinal
                )
                && string.Equals(
                    index.Properties[1].Name,
                    nameof(JobWorkflowInstanceEntity.Id),
                    StringComparison.Ordinal
                )
                && index.GetDatabaseName(store) is { } indexName
            )
            {
                deadlineAtIndex = sql.DelimitIdentifier(indexName);
                break;
            }
        }

        return new WorkflowInstanceRelationalMapping(
            sql.DelimitIdentifier(tableName, entity.GetSchema()),
            Column(nameof(JobWorkflowInstanceEntity.Id)),
            Column(nameof(JobWorkflowInstanceEntity.Name)),
            Column(nameof(JobWorkflowInstanceEntity.RootFunction)),
            Column(nameof(JobWorkflowInstanceEntity.Status)),
            Column(nameof(JobWorkflowInstanceEntity.TenantId)),
            Column(nameof(JobWorkflowInstanceEntity.CorrelationId)),
            Column(nameof(JobWorkflowInstanceEntity.Revision)),
            Column(nameof(JobWorkflowInstanceEntity.EndReason)),
            Column(nameof(JobWorkflowInstanceEntity.DeadlineAt)),
            Column(nameof(JobWorkflowInstanceEntity.CurrentCompensationRound)),
            Column(nameof(JobWorkflowInstanceEntity.RetentionSeconds)),
            Column(nameof(JobWorkflowInstanceEntity.PurgeAfter)),
            Column(nameof(JobWorkflowInstanceEntity.CreatedAt)),
            Column(nameof(JobWorkflowInstanceEntity.CompletedAt)),
            Column(nameof(JobWorkflowInstanceEntity.ChangedAt)),
            deadlineAtIndex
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
        var entity = dbContext.Model.FindEntityType(typeof(JobSignalKeyEntity))
            ?? throw new InvalidOperationException(
                $"{nameof(JobSignalKeyEntity)} is not mapped by the Jobs DbContext."
            );
        var tableName = entity.GetTableName()
            ?? throw new InvalidOperationException(
                $"{nameof(JobSignalKeyEntity)} is not mapped to a relational table."
            );
        var store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var sql = dbContext.GetService<ISqlGenerationHelper>();

        string Column(string propertyName)
        {
            var property = entity.FindProperty(propertyName)
                ?? throw new InvalidOperationException($"{nameof(JobSignalKeyEntity)}.{propertyName} is not mapped.");
            var column = property.GetColumnName(store)
                ?? throw new InvalidOperationException(
                    $"{nameof(JobSignalKeyEntity)}.{propertyName} has no column mapping."
                );
            return sql.DelimitIdentifier(column);
        }

        return new JobSignalKeyRelationalMapping(
            sql.DelimitIdentifier(tableName, entity.GetSchema()),
            Column(nameof(JobSignalKeyEntity.ScopeKey)),
            Column(nameof(JobSignalKeyEntity.SignalName)),
            Column(nameof(JobSignalKeyEntity.Occurrence)),
            Column(nameof(JobSignalKeyEntity.TenantId)),
            Column(nameof(JobSignalKeyEntity.OwnerJobId)),
            Column(nameof(JobSignalKeyEntity.WorkflowId)),
            JobsIndexNames.SingleColumn(entity, nameof(JobSignalKeyEntity.WorkflowId), store, sql),
            Column(nameof(JobSignalKeyEntity.ExpectedVersion)),
            Column(nameof(JobSignalKeyEntity.State)),
            Column(nameof(JobSignalKeyEntity.PayloadVersion)),
            Column(nameof(JobSignalKeyEntity.PayloadDigest)),
            Column(nameof(JobSignalKeyEntity.PendingPayload)),
            Column(nameof(JobSignalKeyEntity.ReceivedAt)),
            Column(nameof(JobSignalKeyEntity.EarlyReplyExpiresAt)),
            Column(nameof(JobSignalKeyEntity.ClosedAt)),
            Column(nameof(JobSignalKeyEntity.WorkflowDeletedAt)),
            Column(nameof(JobSignalKeyEntity.TombstoneExpiresAt))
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
        var entity = dbContext.Model.FindEntityType(typeof(JobSignalQuotaBucketEntity));
        if (entity?.GetTableName() is not { } tableName)
        {
            return null;
        }

        var store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var sql = dbContext.GetService<ISqlGenerationHelper>();

        string Column(string propertyName)
        {
            var property = entity.FindProperty(propertyName)
                ?? throw new InvalidOperationException(
                    $"{nameof(JobSignalQuotaBucketEntity)}.{propertyName} is not mapped."
                );
            var column = property.GetColumnName(store)
                ?? throw new InvalidOperationException(
                    $"{nameof(JobSignalQuotaBucketEntity)}.{propertyName} has no column mapping."
                );
            return sql.DelimitIdentifier(column);
        }

        return new JobSignalQuotaBucketRelationalMapping(
            sql.DelimitIdentifier(tableName, entity.GetSchema()),
            Column(nameof(JobSignalQuotaBucketEntity.ScopeKey)),
            Column(nameof(JobSignalQuotaBucketEntity.SignalName)),
            Column(nameof(JobSignalQuotaBucketEntity.Revision))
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
        var entity = dbContext.Model.FindEntityType(typeof(JobCompensationDescriptorEntity))
            ?? throw new InvalidOperationException(
                $"{nameof(JobCompensationDescriptorEntity)} is not mapped by the Jobs DbContext."
            );
        var tableName = entity.GetTableName()
            ?? throw new InvalidOperationException(
                $"{nameof(JobCompensationDescriptorEntity)} is not mapped to a relational table."
            );
        var store = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var sql = dbContext.GetService<ISqlGenerationHelper>();

        string Column(string propertyName)
        {
            var property = entity.FindProperty(propertyName)
                ?? throw new InvalidOperationException(
                    $"{nameof(JobCompensationDescriptorEntity)}.{propertyName} is not mapped."
                );
            var column = property.GetColumnName(store)
                ?? throw new InvalidOperationException(
                    $"{nameof(JobCompensationDescriptorEntity)}.{propertyName} has no column mapping."
                );
            return sql.DelimitIdentifier(column);
        }

        string? workflowIndex = null;
        foreach (var index in entity.GetIndexes())
        {
            if (
                index.Properties.Count == 3
                && string.Equals(
                    index.Properties[0].Name,
                    nameof(JobCompensationDescriptorEntity.WorkflowId),
                    StringComparison.Ordinal
                )
                && string.Equals(
                    index.Properties[1].Name,
                    nameof(JobCompensationDescriptorEntity.StepId),
                    StringComparison.Ordinal
                )
                && string.Equals(
                    index.Properties[2].Name,
                    nameof(JobCompensationDescriptorEntity.Ordinal),
                    StringComparison.Ordinal
                )
                && index.GetDatabaseName(store) is { } indexName
            )
            {
                workflowIndex = sql.DelimitIdentifier(indexName);
                break;
            }
        }

        return new JobCompensationDescriptorRelationalMapping(
            sql.DelimitIdentifier(tableName, entity.GetSchema()),
            Column(nameof(JobCompensationDescriptorEntity.WorkflowId)),
            Column(nameof(JobCompensationDescriptorEntity.StepId)),
            Column(nameof(JobCompensationDescriptorEntity.Ordinal)),
            Column(nameof(JobCompensationDescriptorEntity.IsArmed)),
            Column(nameof(JobCompensationDescriptorEntity.State)),
            workflowIndex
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
    public static JobsLeaseColumns Create(IEntityType entity, StoreObjectIdentifier store, ISqlGenerationHelper sql)
    {
        var lease = entity.FindComplexProperty(nameof(TimeJobEntity.Lease))
            ?? throw new InvalidOperationException($"{entity.ClrType.Name}.Lease is not mapped.");

        string Column(string propertyName)
        {
            var column = lease.ComplexType.FindProperty(propertyName)?.GetColumnName(store)
                ?? throw new InvalidOperationException(
                    $"{entity.ClrType.Name}.Lease.{propertyName} has no column mapping."
                );
            return sql.DelimitIdentifier(column);
        }

        return new JobsLeaseColumns(
            Column(nameof(RowLeaseSnapshot.Generation)),
            Column(nameof(RowLeaseSnapshot.State)),
            Column(nameof(RowLeaseSnapshot.ExpiresAt)),
            Column(nameof(RowLeaseSnapshot.Holder)),
            Column(nameof(RowLeaseSnapshot.TakeoverCount))
        );
    }
}
