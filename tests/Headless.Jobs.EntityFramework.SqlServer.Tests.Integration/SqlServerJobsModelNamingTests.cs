// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Tests;

/// <summary>
/// SQL Server keeps the Jobs model's PascalCase names: tables, columns, keys, indexes, and constraints all follow the
/// property and entity names, and the raw filter and check SQL reference the PascalCase columns.
/// </summary>
public sealed class SqlServerJobsModelNamingTests : TestBase
{
    // Building the model never opens a connection, so no container is needed.
    private static readonly IModel _Model = JobsModelNaming.BuildDesignTimeModel(SqlServerDialect.Instance, db =>
        db.UseSqlServer("Server=localhost;Database=model_only")
    );

    [Fact]
    public void time_jobs_table_uses_pascal_case_names()
    {
        var entity = _Model.FindEntityType(typeof(TimeJobEntity))!;

        entity.GetTableName().Should().Be("TimeJobs");
        entity.ColumnName(nameof(TimeJobEntity.ScheduledAt)).Should().Be("ScheduledAt");
        entity.ColumnName(nameof(TimeJobEntity.AuthoredScheduledAt)).Should().Be("AuthoredScheduledAt");
        entity.LeaseColumnName(nameof(RowLeaseSnapshot.ExpiresAt)).Should().Be("LeaseExpiresAt");
        entity.FindPrimaryKey()!.GetName().Should().Be("PK_TimeJobs");
        entity.GetForeignKeys().Single().GetConstraintName().Should().Be("FK_TimeJobs_TimeJobs_ParentId");
        entity
            .IndexNames()
            .Should()
            .Contain([
                "IX_TimeJobs_ParentId",
                "IX_TimeJobs_WorkflowId",
                "IX_TimeJobs_WorkflowId_ResultName",
                "IX_TimeJobs_ActiveLease",
                "IX_TimeJobs_Retention",
                "IX_TimeJobs_Status_ScheduledAt",
                "IX_TimeJobs_ScheduledAt_Id",
                "IX_TimeJobs_Function_FailureFingerprint_Status",
                "UX_TimeJobs_KeyGeneration_Tenant",
                "UX_TimeJobs_CurrentKey_System",
            ]);
        entity
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "IX_TimeJobs_ScheduledAt_Id", StringComparison.Ordinal)
            )
            .Properties.Select(static p => p.Name)
            .Should()
            .Equal(nameof(TimeJobEntity.ScheduledAt), nameof(TimeJobEntity.Id));
    }

    [Fact]
    public void keyed_check_constraint_references_pascal_case_columns()
    {
        var entity = _Model.FindEntityType(typeof(TimeJobEntity))!;

        var check = entity.GetCheckConstraints().Single();
        check.Name.Should().Be("CK_TimeJobs_KeyedMetadata");
        check.Sql.Should().Contain("[BusinessKey]").And.Contain("[IsCurrentGeneration]");
    }

    [Fact]
    public void cron_tables_use_pascal_case_names()
    {
        var cron = _Model.FindEntityType(typeof(CronJobEntity))!;
        cron.GetTableName().Should().Be("CronJobs");
        cron.FindPrimaryKey()!.GetName().Should().Be("PK_CronJobs");
        cron.IndexNames().Should().Contain("IX_CronJobs_Function_Expression");

        var occurrence = _Model.FindEntityType(typeof(CronJobOccurrenceEntity<CronJobEntity>))!;
        occurrence.GetTableName().Should().Be("CronJobOccurrences");
        occurrence.ColumnName(nameof(CronJobOccurrenceEntity<>.CronJobId)).Should().Be("CronJobId");
        occurrence
            .GetForeignKeys()
            .Single()
            .GetConstraintName()
            .Should()
            .Be("FK_CronJobOccurrences_CronJobs_CronJobId");
        occurrence
            .GetIndexes()
            .Single(index =>
                string.Equals(
                    index.GetDatabaseName(),
                    "UQ_CronJobOccurrences_CronJobId_ScheduledAt",
                    StringComparison.Ordinal
                )
            )
            .GetFilter()
            .Should()
            .Be("[Status] IN ('Idle', 'Queued', 'InProgress')");

        occurrence
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "IX_CronJobOccurrences_ActiveLease", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Be("[LeaseState] = 1");
    }

    [Fact]
    public void reservation_table_uses_pascal_case_names()
    {
        var entity = _Model.FindEntityType(typeof(JobIdempotencyReservationEntity))!;

        entity.GetTableName().Should().Be("TimeJobIdempotencyReservations");
        entity.FindPrimaryKey()!.GetName().Should().Be("PK_TimeJobIdempotencyReservations");
        entity.IndexNames().Should().Equal("IX_TimeJobIdempotencyReservations_ExpiresAt");
    }

    [Fact]
    public void workflow_instances_table_uses_pascal_case_names()
    {
        var entity = _Model.FindEntityType(typeof(JobWorkflowInstanceEntity))!;

        entity.GetTableName().Should().Be("WorkflowInstances");
        entity.ColumnName(nameof(JobWorkflowInstanceEntity.RootFunction)).Should().Be("RootFunction");
        entity.ColumnName(nameof(JobWorkflowInstanceEntity.DeadlineAt)).Should().Be("DeadlineAt");
        entity.ColumnName(nameof(JobWorkflowInstanceEntity.PurgeAfter)).Should().Be("PurgeAfter");
        entity.FindPrimaryKey()!.GetName().Should().Be("PK_WorkflowInstances");
        entity
            .IndexNames()
            .Should()
            .Contain([
                "IX_WorkflowInstances_Status_CreatedAt",
                "IX_WorkflowInstances_DeadlineAt_Id",
                "IX_WorkflowInstances_PurgeAfter",
                "IX_WorkflowInstances_ChangedAt_Id",
            ]);
        entity
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "IX_WorkflowInstances_DeadlineAt_Id", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Be("\"Status\" = 'Running' AND \"EndReason\" IS NULL AND \"DeadlineAt\" IS NOT NULL");
    }

    [Fact]
    public void job_values_table_uses_pascal_case_names()
    {
        var entity = _Model.FindEntityType(typeof(JobValueEntity))!;

        entity.GetTableName().Should().Be("JobValues");
        entity.ColumnName(nameof(JobValueEntity.OwnerKind)).Should().Be("OwnerKind");
        entity.ColumnName(nameof(JobValueEntity.OwnerId)).Should().Be("OwnerId");
        entity.ColumnName(nameof(JobValueEntity.ValueKind)).Should().Be("ValueKind");
        entity.ColumnName(nameof(JobValueEntity.SavedAt)).Should().Be("SavedAt");
        entity.FindPrimaryKey()!.GetName().Should().Be("PK_JobValues");
    }

    [Fact]
    public void occurrence_status_filters_follow_a_status_column_renamed_after_the_jobs_configuration()
    {
        // The consumer renames the column in OnModelCreating, after the Jobs configurations ran; the filters must name
        // the final column or the index DDL fails, and on PostgreSQL the cron insert's ON CONFLICT predicate no longer
        // matches the unique index.
        var model = JobsModelNaming.BuildDesignTimeModel(
            SqlServerDialect.Instance,
            db => db.UseSqlServer("Server=localhost;Database=model_only"),
            modelBuilder =>
                modelBuilder
                    .Entity<CronJobOccurrenceEntity<CronJobEntity>>()
                    .Property(x => x.Status)
                    .HasColumnName("occurrence_status")
        );
        var occurrence = model.FindEntityType(typeof(CronJobOccurrenceEntity<CronJobEntity>))!;

        string? filterOf(string indexName) =>
            occurrence
                .GetIndexes()
                .Single(index => string.Equals(index.GetDatabaseName(), indexName, StringComparison.Ordinal))
                .GetFilter();

        filterOf("IX_CronJobOccurrences_ScheduledAt_Id_Claimable")
            .Should()
            .Be("[occurrence_status] IN ('Idle', 'Queued')");
        filterOf("UQ_CronJobOccurrences_CronJobId_ScheduledAt")
            .Should()
            .Be("[occurrence_status] IN ('Idle', 'Queued', 'InProgress')");
        filterOf("IX_CronJobOccurrences_Status_ScheduledAt").Should().Be("[occurrence_status] <> 'Succeeded'");
    }

    [Fact]
    public void active_lease_filters_follow_a_lease_state_column_renamed_after_the_jobs_configuration()
    {
        var model = JobsModelNaming.BuildDesignTimeModel(
            SqlServerDialect.Instance,
            db => db.UseSqlServer("Server=localhost;Database=model_only"),
            modelBuilder =>
            {
                modelBuilder
                    .Entity<TimeJobEntity>()
                    .ComplexProperty(x => x.Lease)
                    .Property(x => x.State)
                    .HasColumnName("job_lease_state");
                modelBuilder
                    .Entity<CronJobOccurrenceEntity<CronJobEntity>>()
                    .ComplexProperty(x => x.Lease)
                    .Property(x => x.State)
                    .HasColumnName("occurrence_lease_state");
            }
        );

        var timeJob = model.FindEntityType(typeof(TimeJobEntity))!;
        var occurrence = model.FindEntityType(typeof(CronJobOccurrenceEntity<CronJobEntity>))!;

        timeJob
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "IX_TimeJobs_ActiveLease", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Be("[job_lease_state] = 1");
        occurrence
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "IX_CronJobOccurrences_ActiveLease", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Be("[occurrence_lease_state] = 1");
    }

    [Fact]
    public void finalized_sql_server_model_rejects_non_ordinal_decision_column_collations()
    {
        var actDecisionPath = () =>
            JobsModelNaming.BuildDesignTimeModel(
                SqlServerDialect.Instance,
                db => db.UseSqlServer("Server=localhost;Database=model_only"),
                modelBuilder =>
                    modelBuilder
                        .Entity<TimeJobEntity>()
                        .Property(x => x.DecisionPath)
                        .UseCollation("Latin1_General_100_CI_AS")
            );
        actDecisionPath
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*Latin1_General_100_BIN2*DecisionPath*");

        var actSelectedPath = () =>
            JobsModelNaming.BuildDesignTimeModel(
                SqlServerDialect.Instance,
                db => db.UseSqlServer("Server=localhost;Database=model_only"),
                modelBuilder =>
                    modelBuilder
                        .Entity<TimeJobEntity>()
                        .Property(x => x.SelectedDecisionPath)
                        .UseCollation("Latin1_General_100_CI_AS")
            );
        actSelectedPath
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*Latin1_General_100_BIN2*SelectedDecisionPath*");
    }

    [Fact]
    public void job_signal_keys_table_uses_pascal_case_names_filtered_indexes_and_ordinal_collations()
    {
        var entity = _Model.FindEntityType(typeof(JobSignalKeyEntity))!;

        entity.GetTableName().Should().Be("JobSignalKeys");
        entity.FindPrimaryKey()!.GetName().Should().Be("PK_JobSignalKeys");
        entity.FindPrimaryKey()!.Properties.Select(static p => p.Name).Should().Equal(nameof(JobSignalKeyEntity.Id));
        entity
            .IndexNames()
            .Should()
            .Contain([
                "IX_JobSignalKeys_Key",
                "IX_JobSignalKeys_OwnerJobId",
                "IX_JobSignalKeys_WorkflowId",
                "IX_JobSignalKeys_Unmatched",
                "IX_JobSignalKeys_Unmatched_ReceivedAt",
                "IX_JobSignalKeys_EarlyReplyExpiresAt",
                "IX_JobSignalKeys_TombstoneExpiresAt",
            ]);

        foreach (
            var propName in new[]
            {
                nameof(JobSignalKeyEntity.ScopeKey),
                nameof(JobSignalKeyEntity.SignalName),
                nameof(JobSignalKeyEntity.Occurrence),
                nameof(JobSignalKeyEntity.TenantId),
                nameof(JobSignalKeyEntity.ExpectedVersion),
                nameof(JobSignalKeyEntity.PayloadVersion),
                nameof(JobSignalKeyEntity.PayloadDigest),
            }
        )
        {
            entity.FindProperty(propName)!.GetCollation().Should().Be("Latin1_General_100_BIN2");
        }

        var timeJob = _Model.FindEntityType(typeof(TimeJobEntity))!;
        foreach (
            var propName in new[]
            {
                nameof(TimeJobEntity.SignalName),
                nameof(TimeJobEntity.SignalVersion),
                nameof(TimeJobEntity.SignalOccurrence),
            }
        )
        {
            timeJob.FindProperty(propName)!.GetCollation().Should().Be("Latin1_General_100_BIN2");
        }

        var actSignalOccurrence = () =>
            JobsModelNaming.BuildDesignTimeModel(
                SqlServerDialect.Instance,
                db => db.UseSqlServer("Server=localhost;Database=model_only"),
                modelBuilder =>
                    modelBuilder
                        .Entity<TimeJobEntity>()
                        .Property(x => x.SignalOccurrence)
                        .UseCollation("Latin1_General_100_CI_AS")
            );
        actSignalOccurrence
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*Latin1_General_100_BIN2*SignalOccurrence*");
    }

    [Fact]
    public void compensation_and_workflow_event_tables_use_pascal_case_names_and_ordinal_collations()
    {
        var comp = _Model.FindEntityType(typeof(JobCompensationDescriptorEntity))!;
        comp.GetTableName().Should().Be("JobCompensationDescriptors");
        comp.FindPrimaryKey()!.GetName().Should().Be("PK_JobCompensationDescriptors");
        comp.FindProperty(nameof(JobCompensationDescriptorEntity.OperationKey))!
            .GetCollation()
            .Should()
            .Be("Latin1_General_100_BIN2");
        comp.FindProperty(nameof(JobCompensationDescriptorEntity.Function))!
            .GetCollation()
            .Should()
            .Be("Latin1_General_100_BIN2");

        var events = _Model.FindEntityType(typeof(JobWorkflowEventEntity))!;
        events.GetTableName().Should().Be("JobWorkflowEvents");
        events.FindPrimaryKey()!.GetName().Should().Be("PK_JobWorkflowEvents");

        var timeJob = _Model.FindEntityType(typeof(TimeJobEntity))!;
        timeJob.IndexNames().Should().Contain("IX_TimeJobs_DispatchGrace");
        timeJob
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "IX_TimeJobs_DispatchGrace", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Contain("[WorkflowId] IS NOT NULL");
    }
}
