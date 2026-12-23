// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Jobs.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.Jobs;

/// <summary>
/// EF Core mapping for durable workflow compensation descriptors. Surrogate PK keeps the clustered index narrow on SQL
/// Server while unique indexes enforce ordinal ordering per step and duplicate-registration identity under ordinal
/// collation within SQL Server's 900-byte key limit.
/// </summary>
internal static class JobCompensationDescriptorConfigurations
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
        var entity = builder.Entity<JobCompensationDescriptorEntity>();
        entity.ExcludeFromAudit();

        var table = JobsStorageNaming.Table(style, JobsStorageNaming.JobCompensationDescriptors);
        var isSqlite = string.Equals(providerName, JobsSqlDialects.Sqlite, StringComparison.Ordinal);

        entity.HasKey(row => row.Id).HasName(HeadlessStorageNaming.PrimaryKeyName(style, table));
        entity.Property(row => row.Id).ValueGeneratedNever();

        entity.Property(row => row.WorkflowId).IsRequired();
        entity.Property(row => row.StepId).IsRequired();
        entity.Property(row => row.Ordinal).IsRequired();
        entity.Property(row => row.IsStatic).IsRequired().HasDefaultValue(value: false);
        entity.Property(row => row.IsArmed).IsRequired().HasDefaultValue(value: false);
        var armedAt = entity.Property(row => row.ArmedAt).IsRequired(false);

        entity
            .Property(row => row.Function)
            .IsRequired()
            .HasMaxLength(JobContract.NameMaxLength)
            .HasConversion(value => JobContract.ValidateName(value), value => value);
        entity
            .Property(row => row.ContractVersion)
            .IsRequired()
            .HasMaxLength(JobContract.VersionMaxLength)
            .HasConversion(value => JobContract.ValidateVersion(value), value => value);
        entity.Property(row => row.HasExplicitOperationKey).IsRequired().HasDefaultValue(value: false);
        entity.Property(row => row.OperationKey).IsRequired().HasMaxLength(JobContract.NameMaxLength);
        entity.Property(row => row.Request).IsRequired(false);
        entity.Property(row => row.RequestDigest).IsRequired().HasMaxLength(64);
        entity.Property(row => row.RequestPayloadBytes).IsRequired().HasDefaultValue(0);
        entity.Property(row => row.Description).IsRequired(false);
        entity.Property(row => row.Retries).IsRequired();
        entity.Property(row => row.RetryIntervals).IsRequired(false);
        entity.Property(row => row.Culture).IsRequired(false).HasMaxLength(JobContract.CultureMaxLength);
        entity.Property(row => row.UICulture).IsRequired(false).HasMaxLength(JobContract.CultureMaxLength);
        entity.Property(row => row.AttemptTimeoutTicks).IsRequired();
        entity.Property(row => row.State).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property(row => row.UndoJobId).IsRequired(false);
        entity.Property(row => row.WaivedBy).IsRequired(false).HasMaxLength(JobWorkflowRepair.ActorMaxLength);
        entity.Property(row => row.WaivedReason).IsRequired(false).HasMaxLength(JobWorkflowRepair.ReasonMaxLength);
        var waivedAt = entity.Property(row => row.WaivedAt).IsRequired(false);
        var createdAt = entity.Property(row => row.CreatedAt).IsRequired();

        if (isSqlite)
        {
            armedAt.HasConversion(_SqliteNullableUtcTicksConverter);
            waivedAt.HasConversion(_SqliteNullableUtcTicksConverter);
            createdAt.HasConversion(_SqliteUtcTicksConverter);
        }

        if (contractCollation is not null)
        {
            entity.Property(row => row.Function).UseCollation(contractCollation);
            entity.Property(row => row.ContractVersion).UseCollation(contractCollation);
            entity.Property(row => row.OperationKey).UseCollation(contractCollation);
            entity.Property(row => row.RequestDigest).UseCollation(contractCollation);
        }

        var undoJobCol = JobsStorageNaming.QuotedColumn(style, nameof(JobCompensationDescriptorEntity.UndoJobId));

        entity
            .HasIndex(row => new { row.StepId, row.Ordinal })
            .IsUnique()
            .HasDatabaseName(JobsStorageNaming.Name(style, "UX", table, "StepId", "Ordinal"));

        // Max UTF-16 key width on SQL Server: 16 (Guid) + 400 (Function) + 1 (bit) + 400 (OperationKey) = 817 bytes <= 900.
        entity
            .HasIndex(row => new
            {
                row.StepId,
                row.Function,
                row.HasExplicitOperationKey,
                row.OperationKey,
            })
            .IsUnique()
            .HasDatabaseName(JobsStorageNaming.Name(style, "UX", table, "Identity"));

        entity
            .HasIndex(row => new
            {
                row.WorkflowId,
                row.StepId,
                row.Ordinal,
            })
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "WorkflowId", "StepId", "Ordinal"));

        entity
            .HasIndex(row => row.UndoJobId)
            .HasFilter($"{undoJobCol} IS NOT NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "UndoJobId"));

        entity.ToTable(table, schema);
        entity.ApplyJobsColumnNaming(style);
        // Keep PostgreSQL 18's auto-generated <table>_<column>_not_null constraint name under the 63-byte identifier limit.
        entity
            .Property(row => row.HasExplicitOperationKey)
            .HasColumnName(style == StorageNamingStyle.SnakeCase ? "has_explicit_key" : "HasExplicitKey");
    }

    internal static void ValidateOrdinalScope(DbContext context)
    {
        var requiredCollation = JobsContractCollation.Require(
            context.Database.ProviderName,
            "Workflow compensation requires PostgreSQL, SQL Server, or the in-memory provider."
        );

        var model = context.GetService<IDesignTimeModel>().Model;
        var entity = model.FindEntityType(typeof(JobCompensationDescriptorEntity));
        if (entity is null || entity.GetTableName() is null)
        {
            throw new InvalidOperationException(
                "Workflow compensation requires the compensation-descriptor mapping. Call modelBuilder.FinalizeJobsModel<TTimeJob>(this) "
                    + "at the end of OnModelCreating after all consumer mappings, then initialize the database from that model."
            );
        }

        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        foreach (
            var name in new[]
            {
                nameof(JobCompensationDescriptorEntity.Function),
                nameof(JobCompensationDescriptorEntity.ContractVersion),
                nameof(JobCompensationDescriptorEntity.OperationKey),
                nameof(JobCompensationDescriptorEntity.RequestDigest),
            }
        )
        {
            var collation = entity.FindProperty(name)!.GetCollation(table) ?? model.GetCollation();
            if (!string.Equals(collation, requiredCollation, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Workflow compensation requires explicit collation '{requiredCollation}' for {nameof(JobCompensationDescriptorEntity)}.{name}. "
                        + "Ensure JobCompensationDescriptorConfigurations runs with contractCollation and initialize the database from that model."
                );
            }
        }
    }
}
