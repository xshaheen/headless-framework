// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Jobs.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.Jobs;

/// <summary>EF Core mapping for the append-only workflow instance lifecycle event audit table.</summary>
internal static class JobWorkflowEventConfigurations
{
    private static readonly ValueConverter<DateTimeOffset, long> _SqliteUtcTicksConverter = new(
        static value => value.UtcTicks,
        static ticks => new DateTimeOffset(ticks, TimeSpan.Zero)
    );

    internal static void Configure(
        ModelBuilder builder,
        string schema,
        StorageNamingStyle style,
        string? contractCollation,
        string? providerName = null
    )
    {
        var entity = builder.Entity<JobWorkflowEventEntity>();
        entity.ExcludeFromAudit();

        var table = JobsStorageNaming.Table(style, JobsStorageNaming.JobWorkflowEvents);
        var isSqlite = string.Equals(providerName, JobsSqlDialects.Sqlite, StringComparison.Ordinal);

        entity
            .HasKey(row => new { row.WorkflowId, row.Revision })
            .HasName(HeadlessStorageNaming.PrimaryKeyName(style, table));

        entity.Property(row => row.WorkflowId).IsRequired();
        entity.Property(row => row.Revision).IsRequired();
        entity.Property(row => row.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property(row => row.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property(row => row.EndReason).HasConversion<string>().HasMaxLength(32).IsRequired(false);
        entity.Property(row => row.CompensationRound).IsRequired(false);
        entity.Property(row => row.TargetJobId).IsRequired(false);
        entity.Property(row => row.Actor).IsRequired(false).HasMaxLength(JobWorkflowRepair.ActorMaxLength);
        entity.Property(row => row.Reason).IsRequired(false).HasMaxLength(JobWorkflowRepair.ReasonMaxLength);
        entity
            .Property(row => row.Diagnostics)
            .IsRequired(false)
            .HasMaxLength(JobWorkflowEventEntity.DiagnosticsMaxLength);

        var occurredAt = entity.Property(row => row.OccurredAt).IsRequired();
        if (isSqlite)
        {
            occurredAt.HasConversion(_SqliteUtcTicksConverter);
        }

        if (contractCollation is not null)
        {
            entity.Property(row => row.Actor).UseCollation(contractCollation);
        }

        entity.ToTable(table, schema);
        entity.ApplyJobsColumnNaming(style);
    }
}
