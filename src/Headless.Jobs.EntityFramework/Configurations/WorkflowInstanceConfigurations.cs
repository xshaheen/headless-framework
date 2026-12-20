// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.EntityFramework;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Headless.Jobs;

/// <summary>EF Core mapping of the Jobs workflow-instance table.</summary>
internal static class WorkflowInstanceConfigurations
{
    internal static void Configure(
        ModelBuilder builder,
        string schema,
        StorageNamingStyle style,
        string? contractCollation
    )
    {
        var entity = builder.Entity<JobWorkflowInstanceEntity>();
        entity.ExcludeFromAudit();

        var table = JobsStorageNaming.Table(style, JobsStorageNaming.WorkflowInstances);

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
        entity.Property(x => x.CancelRequested).IsRequired().HasDefaultValue(value: false);
        entity.Property(x => x.RetentionSeconds).IsRequired(false);
        entity.Property(x => x.PurgeAfter).IsRequired(false);
        entity.Property(x => x.CreatedAt).IsRequired();
        entity.Property(x => x.CompletedAt).IsRequired(false);

        if (contractCollation is not null)
        {
            entity.Property(x => x.Name).UseCollation(contractCollation);
            entity.Property(x => x.RootFunction).UseCollation(contractCollation);
            entity.Property(x => x.TenantId).UseCollation(contractCollation);
        }

        entity
            .HasIndex("Status", "CreatedAt")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Status", "CreatedAt"));

        entity.HasIndex("PurgeAfter").HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "PurgeAfter"));

        JobsChangeMarkerModelConfiguration.ConfigureColumn(entity, style, table);

        entity.ToTable(table, schema);
        entity.ApplyJobsColumnNaming(style);
    }
}
