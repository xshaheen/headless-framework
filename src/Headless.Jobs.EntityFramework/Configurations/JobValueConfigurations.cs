// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs;

/// <summary>EF Core mapping of the Jobs durable values table (step results and per-job checkpoints).</summary>
internal static class JobValueConfigurations
{
    internal static void Configure(
        ModelBuilder builder,
        string schema,
        StorageNamingStyle style,
        string? contractCollation
    )
    {
        var entity = builder.Entity<JobValueEntity>();
        entity.ExcludeFromAudit();

        var table = JobsStorageNaming.Table(style, JobsStorageNaming.JobValues);

        entity
            .HasKey(x => new
            {
                x.OwnerKind,
                x.OwnerId,
                x.ValueKind,
                x.Name,
            })
            .HasName(HeadlessStorageNaming.PrimaryKeyName(style, table));

        entity.Property(x => x.OwnerKind).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property(x => x.OwnerId).IsRequired();
        entity.Property(x => x.ValueKind).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity
            .Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(JobContract.NameMaxLength)
            .HasConversion(value => JobContract.ValidateName(value), value => value);
        entity
            .Property(x => x.Version)
            .IsRequired()
            .HasMaxLength(JobContract.VersionMaxLength)
            .HasConversion(value => JobContract.ValidateVersion(value), value => value);
        entity.Property(x => x.Payload).IsRequired();
        entity.Property(x => x.SavedAt).IsRequired();

        if (contractCollation is not null)
        {
            entity.Property(x => x.Name).UseCollation(contractCollation);
            entity.Property(x => x.Version).UseCollation(contractCollation);
        }

        entity.ToTable(table, schema);
        entity.ApplyJobsColumnNaming(style);
    }
}
