// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Tests;

/// <summary>
/// PostgreSQL folds unquoted identifiers to lower case, so the Jobs model must name every table, column, key, index,
/// and constraint in snake_case there, and write its raw filter and check SQL against the snake_case columns.
/// </summary>
public sealed class PostgreSqlJobsModelNamingTests : TestBase
{
    // Building the model never opens a connection, so no container is needed.
    private static readonly IModel _Model = JobsModelNaming.BuildDesignTimeModel(PostgreSqlDialect.Instance, db =>
        db.UseNpgsql("Host=localhost;Database=model_only")
    );

    [Fact]
    public void time_jobs_table_uses_snake_case_names()
    {
        var entity = _Model.FindEntityType(typeof(TimeJobEntity))!;

        entity.GetTableName().Should().Be("time_jobs");
        entity.ColumnName(nameof(TimeJobEntity.ScheduledAt)).Should().Be("scheduled_at");
        entity.ColumnName(nameof(TimeJobEntity.AuthoredScheduledAt)).Should().Be("authored_scheduled_at");
        entity.LeaseColumnName(nameof(RowLeaseSnapshot.ExpiresAt)).Should().Be("lease_expires_at");
        entity.ColumnName(nameof(TimeJobEntity.IsCurrentGeneration)).Should().Be("is_current_generation");
        entity.FindPrimaryKey()!.GetName().Should().Be("pk_time_jobs");
        entity.GetForeignKeys().Single().GetConstraintName().Should().Be("fk_time_jobs_time_jobs_parent_id");
        entity
            .IndexNames()
            .Should()
            .Contain([
                "ix_time_jobs_parent_id",
                "ix_time_jobs_workflow_id",
                "ix_time_jobs_workflow_id_result_name",
                "ix_time_jobs_active_lease",
                "ix_time_jobs_retention",
                "ix_time_jobs_status_scheduled_at",
                "ix_time_jobs_scheduled_at_id",
                "ix_time_jobs_function_failure_fingerprint_status",
                "ux_time_jobs_key_generation_tenant",
                "ux_time_jobs_current_key_system",
            ]);
        entity
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "ix_time_jobs_scheduled_at_id", StringComparison.Ordinal)
            )
            .Properties.Select(static p => p.Name)
            .Should()
            .Equal(nameof(TimeJobEntity.ScheduledAt), nameof(TimeJobEntity.Id), nameof(TimeJobEntity.Status));
    }

    [Fact]
    public void keyed_filters_and_check_constraint_reference_snake_case_columns()
    {
        var entity = _Model.FindEntityType(typeof(TimeJobEntity))!;

        var check = entity.GetCheckConstraints().Single();
        check.Name.Should().Be("ck_time_jobs_keyed_metadata");
        check.Sql.Should().Contain("business_key IS NULL").And.Contain("is_current_generation IS NOT NULL");
        check.Sql.Should().NotContain("BusinessKey");

        entity
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "ux_time_jobs_current_key_tenant", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Contain("tenant_id IS NOT NULL");
    }

    [Fact]
    public void cron_tables_use_snake_case_names()
    {
        var cron = _Model.FindEntityType(typeof(CronJobEntity))!;
        cron.GetTableName().Should().Be("cron_jobs");
        cron.ColumnName(nameof(CronJobEntity.NextDueAt)).Should().Be("next_due_at");
        cron.FindPrimaryKey()!.GetName().Should().Be("pk_cron_jobs");
        cron.IndexNames().Should().Contain("ix_cron_jobs_function_expression");

        var occurrence = _Model.FindEntityType(typeof(CronJobOccurrenceEntity<CronJobEntity>))!;
        occurrence.GetTableName().Should().Be("cron_job_occurrences");
        occurrence.ColumnName(nameof(CronJobOccurrenceEntity<>.CronJobId)).Should().Be("cron_job_id");
        occurrence.FindPrimaryKey()!.GetName().Should().Be("pk_cron_job_occurrences");
        occurrence
            .GetForeignKeys()
            .Single()
            .GetConstraintName()
            .Should()
            .Be("fk_cron_job_occurrences_cron_jobs_cron_job_id");

        var unique = occurrence
            .GetIndexes()
            .Single(index =>
                string.Equals(
                    index.GetDatabaseName(),
                    "uq_cron_job_occurrences_cron_job_id_scheduled_at",
                    StringComparison.Ordinal
                )
            );

        unique.GetFilter().Should().Be("status IN ('Idle', 'Queued', 'InProgress')");

        var activeLease = occurrence
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "ix_cron_job_occurrences_active_lease", StringComparison.Ordinal)
            );
        activeLease.GetFilter().Should().Be("lease_state = 1");
    }

    [Fact]
    public void reservation_table_uses_snake_case_names()
    {
        var entity = _Model.FindEntityType(typeof(JobIdempotencyReservationEntity))!;

        entity.GetTableName().Should().Be("time_job_idempotency_reservations");
        entity.ColumnName(nameof(JobIdempotencyReservationEntity.IdempotencyKey)).Should().Be("idempotency_key");
        entity.FindPrimaryKey()!.GetName().Should().Be("pk_time_job_idempotency_reservations");
        entity.IndexNames().Should().Equal("ix_time_job_idempotency_reservations_expires_at");
    }

    [Fact]
    public void workflow_instances_table_uses_snake_case_names()
    {
        var entity = _Model.FindEntityType(typeof(JobWorkflowInstanceEntity))!;

        entity.GetTableName().Should().Be("workflow_instances");
        entity.ColumnName(nameof(JobWorkflowInstanceEntity.RootFunction)).Should().Be("root_function");
        entity.ColumnName(nameof(JobWorkflowInstanceEntity.DeadlineAt)).Should().Be("deadline_at");
        entity.ColumnName(nameof(JobWorkflowInstanceEntity.PurgeAfter)).Should().Be("purge_after");
        entity.FindPrimaryKey()!.GetName().Should().Be("pk_workflow_instances");
        entity
            .IndexNames()
            .Should()
            .Contain([
                "ix_workflow_instances_status_created_at",
                "ix_workflow_instances_deadline_at_id",
                "ix_workflow_instances_purge_after",
                "ix_workflow_instances_changed_at_id",
            ]);
        entity
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "ix_workflow_instances_deadline_at_id", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Be("\"status\" = 'Running' AND \"end_reason\" IS NULL AND \"deadline_at\" IS NOT NULL");
    }

    [Fact]
    public void job_values_table_uses_snake_case_names()
    {
        var entity = _Model.FindEntityType(typeof(JobValueEntity))!;

        entity.GetTableName().Should().Be("job_values");
        entity.ColumnName(nameof(JobValueEntity.OwnerKind)).Should().Be("owner_kind");
        entity.ColumnName(nameof(JobValueEntity.OwnerId)).Should().Be("owner_id");
        entity.ColumnName(nameof(JobValueEntity.ValueKind)).Should().Be("value_kind");
        entity.ColumnName(nameof(JobValueEntity.SavedAt)).Should().Be("saved_at");
        entity.FindPrimaryKey()!.GetName().Should().Be("pk_job_values");
    }

    [Fact]
    public void job_signal_keys_table_uses_snake_case_names_and_filtered_indexes()
    {
        var entity = _Model.FindEntityType(typeof(JobSignalKeyEntity))!;

        entity.GetTableName().Should().Be("job_signal_keys");
        entity.ColumnName(nameof(JobSignalKeyEntity.ScopeKey)).Should().Be("scope_key");
        entity.ColumnName(nameof(JobSignalKeyEntity.SignalName)).Should().Be("signal_name");
        entity.ColumnName(nameof(JobSignalKeyEntity.Occurrence)).Should().Be("occurrence");
        entity.FindPrimaryKey()!.GetName().Should().Be("pk_job_signal_keys");
        entity.FindPrimaryKey()!.Properties.Select(static p => p.Name).Should().Equal(nameof(JobSignalKeyEntity.Id));
        entity
            .IndexNames()
            .Should()
            .Contain([
                "ix_job_signal_keys_key",
                "ix_job_signal_keys_owner_job_id",
                "ix_job_signal_keys_workflow_id",
                "ix_job_signal_keys_unmatched",
                "ix_job_signal_keys_unmatched_received_at",
                "ix_job_signal_keys_early_reply_expires_at",
                "ix_job_signal_keys_tombstone_expires_at",
            ]);
    }

    [Fact]
    public void occurrence_status_filters_follow_a_status_column_renamed_after_the_jobs_configuration()
    {
        // The consumer renames the column in OnModelCreating, after the Jobs configurations ran; the filters must name
        // the final column or the index DDL fails, and on PostgreSQL the cron insert's ON CONFLICT predicate no longer
        // matches the unique index.
        var model = JobsModelNaming.BuildDesignTimeModel(
            PostgreSqlDialect.Instance,
            db => db.UseNpgsql("Host=localhost;Database=model_only"),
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

        filterOf("ix_cron_job_occurrences_scheduled_at_id_claimable")
            .Should()
            .Be("occurrence_status IN ('Idle', 'Queued')");
        filterOf("uq_cron_job_occurrences_cron_job_id_scheduled_at")
            .Should()
            .Be("occurrence_status IN ('Idle', 'Queued', 'InProgress')");
        filterOf("ix_cron_job_occurrences_status_scheduled_at").Should().Be("occurrence_status <> 'Succeeded'");
    }

    [Fact]
    public void active_lease_filters_follow_a_lease_state_column_renamed_after_the_jobs_configuration()
    {
        var model = JobsModelNaming.BuildDesignTimeModel(
            PostgreSqlDialect.Instance,
            db => db.UseNpgsql("Host=localhost;Database=model_only"),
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
                string.Equals(index.GetDatabaseName(), "ix_time_jobs_active_lease", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Be("job_lease_state = 1");
        occurrence
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "ix_cron_job_occurrences_active_lease", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Be("occurrence_lease_state = 1");
    }

    [Fact]
    public void active_lease_configuration_does_not_mutate_unrelated_consumer_entities()
    {
        var model = JobsModelNaming.BuildDesignTimeModel(
            PostgreSqlDialect.Instance,
            db => db.UseNpgsql("Host=localhost;Database=model_only"),
            modelBuilder =>
            {
                modelBuilder.Entity<_ConsumerEntityWithLease>(entity =>
                {
                    entity.HasKey(x => x.Id);
                    entity.HasRowLease(x => x.Lease);
                    entity.ToTable("consumer_items");
                });
            }
        );

        var consumer = model.FindEntityType(typeof(_ConsumerEntityWithLease))!;
        consumer.GetIndexes().Should().BeEmpty("Jobs lease configuration must only index Jobs tables");
    }

    [Fact]
    public void compensation_and_workflow_event_tables_use_snake_case_names_and_ordinal_collations()
    {
        var comp = _Model.FindEntityType(typeof(JobCompensationDescriptorEntity))!;
        comp.GetTableName().Should().Be("job_compensation_descriptors");
        comp.FindPrimaryKey()!.GetName().Should().Be("pk_job_compensation_descriptors");
        comp.FindProperty(nameof(JobCompensationDescriptorEntity.OperationKey))!.GetCollation().Should().Be("C");
        comp.FindProperty(nameof(JobCompensationDescriptorEntity.Function))!.GetCollation().Should().Be("C");

        var events = _Model.FindEntityType(typeof(JobWorkflowEventEntity))!;
        events.GetTableName().Should().Be("job_workflow_events");
        events.FindPrimaryKey()!.GetName().Should().Be("pk_job_workflow_events");

        var timeJob = _Model.FindEntityType(typeof(TimeJobEntity))!;
        timeJob.IndexNames().Should().Contain("ix_time_jobs_dispatch_grace");
        timeJob
            .GetIndexes()
            .Single(index =>
                string.Equals(index.GetDatabaseName(), "ix_time_jobs_dispatch_grace", StringComparison.Ordinal)
            )
            .GetFilter()
            .Should()
            .Contain("workflow_id IS NOT NULL");
    }

    private sealed class _ConsumerEntityWithLease
    {
        public Guid Id { get; set; }

        public string Status { get; set; } = string.Empty;

        public RowLeaseSnapshot Lease { get; set; }
    }
}
