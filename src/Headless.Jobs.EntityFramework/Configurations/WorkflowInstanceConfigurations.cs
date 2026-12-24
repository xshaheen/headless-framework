// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Jobs.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.Jobs;

/// <summary>EF Core mapping of the Jobs workflow-instance table.</summary>
internal static class WorkflowInstanceConfigurations
{
    private static readonly ValueConverter<DateTimeOffset, long> _SqliteUtcTicksConverter = new(
        static value => value.UtcTicks,
        static ticks => new DateTimeOffset(ticks, TimeSpan.Zero)
    );

    private static readonly ValueConverter<DateTimeOffset?, long?> _SqliteNullableUtcTicksConverter = new(
        static value => value.HasValue ? value.Value.UtcTicks : null,
        static ticks => ticks.HasValue ? new DateTimeOffset(ticks.Value, TimeSpan.Zero) : null
    );

    internal static void Configure(
        ModelBuilder builder,
        string schema,
        StorageNamingStyle style,
        string? contractCollation,
        string? providerName = null
    )
    {
        var entity = builder.Entity<JobWorkflowInstanceEntity>();
        entity.ExcludeFromAudit();

        var table = JobsStorageNaming.Table(style, JobsStorageNaming.WorkflowInstances);
        var isSqlite = string.Equals(providerName, JobsSqlDialects.Sqlite, StringComparison.Ordinal);

        entity.HasKey(x => x.Id).HasName(HeadlessStorageNaming.PrimaryKeyName(style, table));
        entity.Property(x => x.Id).ValueGeneratedNever();

        entity
            .Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(JobContract.NameMaxLength)
            .HasConversion(value => JobContract.ValidateName(value), value => value);
        entity
            .Property(x => x.RootFunction)
            .IsRequired()
            .HasMaxLength(JobContract.NameMaxLength)
            .HasConversion(value => JobContract.ValidateName(value), value => value);
        entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property(x => x.TenantId).IsRequired(false).HasMaxLength(JobsTenancyOptions.TenantIdMaxLength);
        entity.Property(x => x.CorrelationId).IsRequired(false).HasMaxLength(CausalScope.IdMaxLength);
        entity.Property(x => x.Revision).IsRequired().HasDefaultValue(1L);
        entity.Property(x => x.EndReason).HasConversion<string>().HasMaxLength(32).IsRequired(false);
        entity.Property(x => x.CurrentCompensationRound).IsRequired().HasDefaultValue(0);
        entity.Ignore(x => x.CancelRequested);
        entity.Property(x => x.RetentionSeconds).IsRequired(false);

        var deadlineAt = entity.Property(x => x.DeadlineAt).IsRequired(false);
        var purgeAfter = entity.Property(x => x.PurgeAfter).IsRequired(false);
        var createdAt = entity.Property(x => x.CreatedAt).IsRequired();
        var completedAt = entity.Property(x => x.CompletedAt).IsRequired(false);

        if (isSqlite)
        {
            deadlineAt.HasConversion(_SqliteNullableUtcTicksConverter);
            purgeAfter.HasConversion(_SqliteNullableUtcTicksConverter);
            createdAt.HasConversion(_SqliteUtcTicksConverter);
            completedAt.HasConversion(_SqliteNullableUtcTicksConverter);
        }

        if (contractCollation is not null)
        {
            entity.Property(x => x.Name).UseCollation(contractCollation);
            entity.Property(x => x.RootFunction).UseCollation(contractCollation);
            entity.Property(x => x.TenantId).UseCollation(contractCollation);
        }

        var purgeAfterCol = JobsStorageNaming.QuotedColumn(style, nameof(JobWorkflowInstanceEntity.PurgeAfter));
        var statusCol = JobsStorageNaming.QuotedColumn(style, nameof(JobWorkflowInstanceEntity.Status));

        entity
            .HasIndex("Status", "CreatedAt")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Status", "CreatedAt"));

        var endReasonCol = JobsStorageNaming.QuotedColumn(style, nameof(JobWorkflowInstanceEntity.EndReason));
        var deadlineCol = JobsStorageNaming.QuotedColumn(style, nameof(JobWorkflowInstanceEntity.DeadlineAt));

        var deadlineIndex = entity
            .HasIndex("DeadlineAt", "Id")
            .HasFilter(
                $"{statusCol} = '{nameof(JobWorkflowStatus.Running)}' AND {endReasonCol} IS NULL AND {deadlineCol} IS NOT NULL"
            )
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "DeadlineAt", "Id"));

        if (string.Equals(providerName, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
        {
            deadlineIndex.HasAnnotation("SqlServer:Include", new[] { nameof(JobWorkflowInstanceEntity.EndReason) });
        }

        // Filtered to final workflows with retention configured, ordered by (PurgeAfter, Id), so the background
        // retention sweep serves candidate reads from the index with no sort and never scans live or unretained rows.
        entity
            .HasIndex(nameof(JobWorkflowInstanceEntity.PurgeAfter), nameof(JobWorkflowInstanceEntity.Id))
            .HasFilter(
                $"{purgeAfterCol} IS NOT NULL AND {statusCol} IN ('{nameof(JobWorkflowStatus.Succeeded)}', '{nameof(JobWorkflowStatus.Failed)}', '{nameof(JobWorkflowStatus.Cancelled)}', '{nameof(JobWorkflowStatus.Compensated)}', '{nameof(JobWorkflowStatus.Resolved)}')"
            )
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "PurgeAfter"));

        JobsChangeMarkerModelConfiguration.ConfigureColumn(entity, style, table);

        entity.ToTable(table, schema);
        entity.ApplyJobsColumnNaming(style);
    }
}
