// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.Jobs;

internal static class JobsKeyedModelConfiguration
{
    // Named after the default time-job table rather than its final mapping: a consumer mapping may rename the table
    // after these are built, and the keyed-operation validator must still find exactly the names written here.
    private static string _Table(StorageNamingStyle style) =>
        JobsStorageNaming.Table(style, JobsStorageNaming.TimeJobs);

    private static string _KeyGenerationTenantIndex(StorageNamingStyle style) =>
        JobsStorageNaming.Name(style, "UX", _Table(style), "KeyGeneration", "Tenant");

    private static string _KeyGenerationSystemIndex(StorageNamingStyle style) =>
        JobsStorageNaming.Name(style, "UX", _Table(style), "KeyGeneration", "System");

    private static string _CurrentKeyTenantIndex(StorageNamingStyle style) =>
        JobsStorageNaming.Name(style, "UX", _Table(style), "CurrentKey", "Tenant");

    private static string _CurrentKeySystemIndex(StorageNamingStyle style) =>
        JobsStorageNaming.Name(style, "UX", _Table(style), "CurrentKey", "System");

    internal static string JoinIdIndexName(StorageNamingStyle style, string tableName) =>
        HeadlessStorageNaming.IndexName(style, tableName, "JoinId");

    internal static string WorkflowIdIndexName(StorageNamingStyle style, string tableName) =>
        HeadlessStorageNaming.IndexName(style, tableName, "WorkflowId");

    internal static string WorkflowResultNameIndexName(StorageNamingStyle style, string tableName) =>
        HeadlessStorageNaming.IndexName(style, tableName, "WorkflowId", "ResultName");

    private static string _KeyedMetadataCheck(StorageNamingStyle style) =>
        JobsStorageNaming.Name(style, "CK", _Table(style), "KeyedMetadata");

    internal static void ValidateOrdinalScope<TTimeJob>(DbContext context)
        where TTimeJob : TimeJobEntity<TTimeJob>, new()
    {
        var requiredCollation = JobsContractCollation.Require(
            context.Database.ProviderName,
            "Keyed Jobs require PostgreSQL, SQL Server, or the in-memory provider."
        );

        // Collations are omitted from EF's runtime model; inspect the finalized model used to generate the schema.
        var model = context.GetService<IDesignTimeModel>().Model;
        var entity = model.FindEntityType(typeof(TTimeJob))!;
        var style = JobsStorageNaming.StyleOf(context);
        var tableName = entity.GetTableName()!;
        string[] requiredUniqueIndexes =
        [
            _KeyGenerationTenantIndex(style),
            _KeyGenerationSystemIndex(style),
            _CurrentKeyTenantIndex(style),
            _CurrentKeySystemIndex(style),
        ];
        if (
            entity.FindCheckConstraint(_KeyedMetadataCheck(style)) is null
            || requiredUniqueIndexes.Any(name =>
                entity.FindIndex(name) is not { IsUnique: true } index || index.GetFilter() is null
            )
        )
        {
            throw new InvalidOperationException(
                "Keyed Jobs require finalized indexes and check constraints. Call modelBuilder.FinalizeJobsModel<TTimeJob>(this) "
                    + "at the end of OnModelCreating after all consumer mappings, then initialize the database from that model."
            );
        }

        var table = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        foreach (
            var name in new[]
            {
                nameof(TimeJobEntity.Function),
                nameof(TimeJobEntity.TenantId),
                nameof(TimeJobEntity.BusinessKey),
            }
        )
        {
            var collation = entity.FindProperty(name)!.GetCollation(table) ?? model.GetCollation();
            if (!string.Equals(collation, requiredCollation, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Keyed Jobs require explicit collation '{requiredCollation}' for {typeof(TTimeJob).Name}.{name}. "
                        + "Configure TimeJobConfigurations with contractCollation (or the matching model default) and apply the consumer migration before using keyed operations."
                );
            }
        }
    }

    internal static void Configure<TTimeJob>(ModelBuilder builder, DbContext context)
        where TTimeJob : TimeJobEntity<TTimeJob>, new()
    {
        var sql = context.GetService<ISqlGenerationHelper>();
        var trueLiteral = context
            .GetService<IRelationalTypeMappingSource>()
            .FindMapping(typeof(bool))!
            .GenerateSqlLiteral(value: true);
        var entity = builder.Entity<TTimeJob>();

        // Ensure SQLite UTC-tick converters exist on the comparable workflow timestamps even for consumer-managed
        // models that constructed TimeJobConfigurations without passing Database.ProviderName.
        if (string.Equals(context.Database.ProviderName, JobsSqlDialects.Sqlite, StringComparison.Ordinal))
        {
            foreach (
                var propertyName in new[]
                {
                    nameof(TimeJobEntity.CancelRequestedAt),
                    nameof(TimeJobEntity.EligibleAt),
                    nameof(TimeJobEntity.IncompatibleBackoffUntil),
                    nameof(TimeJobEntity.AttemptStartedAt),
                }
            )
            {
                if (entity.Metadata.FindProperty(propertyName) is { } property && property.GetValueConverter() is null)
                {
                    property.SetValueConverter(TimeJobConfigurations<TTimeJob>.SqliteNullableUtcTicksConverter);
                }
            }
        }

        // Consumer-managed models (IgnoreModelCustomizer) may configure TimeJobEntity without passing
        // contractCollation; apply ordinal collation on workflow step, result, decision, and signal columns when
        // unset, and reject an explicit incompatible collation so SQL comparisons on SQL Server stay case-sensitive.
        if (JobsContractCollation.TryResolve(context.Database.ProviderName) is { } contractCollation)
        {
            foreach (
                var propertyName in new[]
                {
                    nameof(TimeJobEntity.StepName),
                    nameof(TimeJobEntity.ResultName),
                    nameof(TimeJobEntity.ResultVersion),
                    nameof(TimeJobEntity.DecisionPath),
                    nameof(TimeJobEntity.SelectedDecisionPath),
                    nameof(TimeJobEntity.SignalName),
                    nameof(TimeJobEntity.SignalVersion),
                    nameof(TimeJobEntity.SignalOccurrence),
                }
            )
            {
                if (entity.Metadata.FindProperty(propertyName) is not { } property)
                {
                    continue;
                }

                var existingCollation = property.GetCollation();
                if (existingCollation is null)
                {
                    property.SetCollation(contractCollation);
                }
                else if (!string.Equals(existingCollation, contractCollation, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Workflow identity columns require explicit ordinal collation '{contractCollation}' for "
                            + $"{typeof(TTimeJob).Name}.{propertyName}, but '{existingCollation}' was configured. "
                            + "Remove the overriding collation or configure the required ordinal collation."
                    );
                }
            }
        }

        Configure(entity, JobsStorageNaming.StyleOf(context), sql.DelimitIdentifier, trueLiteral);
    }

    internal static void Configure<TTimeJob>(
        EntityTypeBuilder<TTimeJob> builder,
        StorageNamingStyle style,
        Func<string, string> quote,
        string trueLiteral
    )
        where TTimeJob : TimeJobEntity<TTimeJob>, new()
    {
        var tableName = builder.Metadata.GetTableName()!;
        var table = StoreObjectIdentifier.Table(tableName, builder.Metadata.GetSchema());
        string column(string property) => quote(builder.Metadata.FindProperty(property)!.GetColumnName(table)!);
        var key = column(nameof(TimeJobEntity.BusinessKey));
        var tenant = column(nameof(TimeJobEntity.TenantId));
        var fingerprint = column(nameof(TimeJobEntity.IntentFingerprint));
        var algorithm = column(nameof(TimeJobEntity.FingerprintAlgorithm));
        var generation = column(nameof(TimeJobEntity.Generation));
        var current = column(nameof(TimeJobEntity.IsCurrentGeneration));
        var parent = column(nameof(TimeJobEntity.ParentId));
        var condition = column(nameof(TimeJobEntity.RunCondition));
        var workflow = column(nameof(TimeJobEntity.WorkflowId));
        var resultName = column(nameof(TimeJobEntity.ResultName));
        // The peek and every claim filter to the not-yet-started rows and read them in (ScheduledAt, Id) order. Filtered
        // to those rows, the index stays the size of the backlog instead of the whole history, and the scan reads it in
        // order and stops at its page instead of skipping past every finished row. Built here, from the final column
        // names, because a consumer may rename Status after the Jobs configuration ran. Pass a stable model index name
        // (distinct from the database name) so EF adds this beside the unfiltered (ScheduledAt, Id) due-time index on
        // SQL Server instead of overwriting it.
        builder
            .HasIndex(
                [nameof(TimeJobEntity.ScheduledAt), nameof(TimeJobEntity.Id)],
                "IX_TimeJobs_ScheduledAt_Id_Claimable"
            )
            .HasFilter($"{column(nameof(TimeJobEntity.Status))} IN ('Idle', 'Queued')")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, tableName, "ScheduledAt", "Id", "Claimable"));
        // A join's claim looks up the unfinished rows of its group by JoinId. Only branches carry one, so the filtered
        // index holds the fan-out rows alone and stays small however long the history grows. JoinId never changes
        // after enqueue, so the index is never rewritten by a status change.
        builder
            .HasIndex(nameof(TimeJobEntity.JoinId))
            .HasFilter($"{column(nameof(TimeJobEntity.JoinId))} IS NOT NULL")
            .HasDatabaseName(JoinIdIndexName(style, tableName));
        // Completion-row gating, workflow cancellation, and workflow delete look up members by WorkflowId. Keyed on
        // WorkflowId alone so status writes never move an index entry and locking scans never miss a changing member.
        builder
            .HasIndex(nameof(TimeJobEntity.WorkflowId))
            .HasFilter($"{workflow} IS NOT NULL")
            .HasDatabaseName(WorkflowIdIndexName(style, tableName));
        // Workflow step-result reads resolve the producer or fan-out group by (WorkflowId, ResultName). Filtered so
        // ordinary jobs and unbound workflow steps add zero index entries.
        builder
            .HasIndex(nameof(TimeJobEntity.WorkflowId), nameof(TimeJobEntity.ResultName))
            .HasFilter($"{workflow} IS NOT NULL AND {resultName} IS NOT NULL")
            .HasDatabaseName(WorkflowResultNameIndexName(style, tableName));
        // Interrupted skip-cascade probes look for Idle child rows whose parent is Skipped. Filtering to Idle child
        // rows keeps the periodic probe bounded to the active backlog instead of scanning finished history. Pass a
        // stable model index name (distinct from the database name) so EF adds this beside the unnamed ParentId FK
        // index and overwrites its filter/database name when JobsModelCustomizer runs after consumer ToTable/HasColumnName
        // renames.
        builder
            .HasIndex([nameof(TimeJobEntity.ParentId)], "IX_TimeJobs_ParentId_Idle")
            .HasFilter($"{column(nameof(TimeJobEntity.Status))} = '{nameof(JobStatus.Idle)}' AND {parent} IS NOT NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, tableName, "ParentId", "Idle"));
        // Guarantees at most one compensation job row per (step, ordinal), so crash-replayed round publication is idempotent.
        var compStep = column(nameof(TimeJobEntity.CompensationForStepId));
        builder
            .HasIndex(
                [nameof(TimeJobEntity.CompensationForStepId), nameof(TimeJobEntity.CompensationOrdinal)],
                "UX_TimeJobs_CompensationForStepId_CompensationOrdinal"
            )
            .IsUnique()
            .HasFilter($"{compStep} IS NOT NULL")
            .HasDatabaseName(
                JobsStorageNaming.Name(style, "UX", tableName, "CompensationForStepId", "CompensationOrdinal")
            );
        // Bounded dispatch-grace sweep index covering runnable workflow members (forward and undo; waits and completion
        // rows never carry EligibleAt) ordered by (EligibleAt, Id) so the sweep never scans outside its expired batch.
        // Kept free of `<>` predicates so PostgreSQL's partial-index planner always proves index implication.
        var eligibleAt = column(nameof(TimeJobEntity.EligibleAt));
        builder
            .HasIndex([nameof(TimeJobEntity.EligibleAt), nameof(TimeJobEntity.Id)], "IX_TimeJobs_DispatchGrace")
            .HasFilter(
                $"{workflow} IS NOT NULL AND {eligibleAt} IS NOT NULL AND {column(nameof(TimeJobEntity.Status))} IN ('{nameof(JobStatus.Idle)}', '{nameof(JobStatus.Queued)}')"
            )
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, tableName, "DispatchGrace"));
        // The retention sweep reads one finished status at a time, oldest finish first, and deletes a chain by its root.
        // Filtered to the rows it may delete, so keyed and workflow history, which it must keep, adds nothing to the scan.
        var executedAt = column(nameof(TimeJobEntity.ExecutedAt));
        builder
            .HasIndex(
                [nameof(TimeJobEntity.Status), nameof(TimeJobEntity.ExecutedAt), nameof(TimeJobEntity.Id)],
                "IX_TimeJobs_Retention"
            )
            .HasFilter($"{executedAt} IS NOT NULL AND {parent} IS NULL AND {workflow} IS NULL AND {key} IS NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, tableName, "Retention"));
        // The stalled sweep and the dashboard's lists and counts by status. The succeeded rows, most of the table, stay
        // out, so a job that succeeds leaves the index instead of moving inside it. SQL Server uses the index only for a
        // status it can read as a literal in the statement.
        builder
            .HasIndex(nameof(TimeJobEntity.Status), nameof(TimeJobEntity.ScheduledAt))
            .HasFilter($"{column(nameof(TimeJobEntity.Status))} <> '{nameof(JobStatus.Succeeded)}'")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, tableName, "Status", "ScheduledAt"));
        // Failures group by cause per function: the dashboard counts and lists failed runs by this key. Only a failure has
        // a fingerprint, so a job that never failed adds nothing.
        var failureFingerprint = column(nameof(TimeJobEntity.FailureFingerprint));
        builder
            .HasIndex(
                nameof(TimeJobEntity.Function),
                nameof(TimeJobEntity.FailureFingerprint),
                nameof(TimeJobEntity.Status)
            )
            .HasFilter($"{failureFingerprint} IS NOT NULL")
            .HasDatabaseName(
                HeadlessStorageNaming.IndexName(style, tableName, "Function", "FailureFingerprint", "Status")
            );
        var tenantFilter = $"{key} IS NOT NULL AND {tenant} IS NOT NULL";
        var systemFilter = $"{key} IS NOT NULL AND {tenant} IS NULL";
        builder
            .HasIndex(
                row => new
                {
                    row.TenantId,
                    row.Function,
                    row.BusinessKey,
                    row.Generation,
                },
                _KeyGenerationTenantIndex(style)
            )
            .IsUnique()
            .HasFilter(tenantFilter);
        builder
            .HasIndex(
                row => new
                {
                    row.Function,
                    row.BusinessKey,
                    row.Generation,
                },
                _KeyGenerationSystemIndex(style)
            )
            .IsUnique()
            .HasFilter(systemFilter);
        builder
            .HasIndex(
                row => new
                {
                    row.TenantId,
                    row.Function,
                    row.BusinessKey,
                },
                _CurrentKeyTenantIndex(style)
            )
            .IsUnique()
            .HasFilter($"{tenantFilter} AND {current} = {trueLiteral}");
        builder
            .HasIndex(row => new { row.Function, row.BusinessKey }, _CurrentKeySystemIndex(style))
            .IsUnique()
            .HasFilter($"{systemFilter} AND {current} = {trueLiteral}");
        builder.ToTable(mapping =>
            mapping.HasCheckConstraint(
                _KeyedMetadataCheck(style),
                $"({key} IS NULL AND {fingerprint} IS NULL AND {algorithm} IS NULL AND {generation} IS NULL AND {current} IS NULL) OR "
                    + $"({key} IS NOT NULL AND {key} <> '' AND {fingerprint} IS NOT NULL AND {fingerprint} <> '' AND {algorithm} IS NOT NULL AND {algorithm} <> '' AND {generation} IS NOT NULL AND {generation} > 0 AND {current} IS NOT NULL AND {parent} IS NULL AND {condition} IS NULL AND {workflow} IS NULL)"
            )
        );
    }
}
