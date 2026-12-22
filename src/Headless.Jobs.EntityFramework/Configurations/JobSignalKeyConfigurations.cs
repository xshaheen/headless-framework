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
/// EF Core mapping for the Jobs workflow signal-key and signal-quota-bucket tables. <see cref="JobSignalKeyEntity.Id"/>
/// keeps the clustered primary key narrow on SQL Server while a unique nonclustered index enforces ordinal uniqueness
/// on <c>(ScopeKey, SignalName, Occurrence)</c> up to maximum key widths. Filtered indexes back every lookup,
/// cursor-paged unmatched-reply listing, and bounded sweep.
/// </summary>
internal static class JobSignalKeyConfigurations
{
    private static readonly ValueConverter<DateTimeOffset?, long?> _SqliteUtcTicksConverter = new(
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
        var entity = builder.Entity<JobSignalKeyEntity>();
        entity.ExcludeFromAudit();

        var table = JobsStorageNaming.Table(style, JobsStorageNaming.JobSignalKeys);
        var isSqlite = string.Equals(providerName, JobsSqlDialects.Sqlite, StringComparison.Ordinal);

        // Surrogate clustered PK (16 bytes) keeps max-width Unicode signal keys (up to 1,204 bytes) well below
        // SQL Server's 900-byte clustered key ceiling while the nonclustered unique index stays within 1,700 bytes.
        entity.HasKey(row => row.Id).HasName(HeadlessStorageNaming.PrimaryKeyName(style, table));
        entity.Property(row => row.Id).ValueGeneratedNever();

        entity.Property(row => row.ScopeKey).IsRequired().HasMaxLength(2 + JobsTenancyOptions.TenantIdMaxLength);
        entity
            .Property(row => row.SignalName)
            .IsRequired()
            .HasMaxLength(JobContract.NameMaxLength)
            .HasConversion(value => JobContract.ValidateName(value), value => value);
        entity
            .Property(row => row.Occurrence)
            .IsRequired()
            .HasMaxLength(JobContract.NameMaxLength)
            .HasConversion(value => JobContract.ValidateName(value), value => value);
        entity.Property(row => row.TenantId).IsRequired(false).HasMaxLength(JobsTenancyOptions.TenantIdMaxLength);
        entity.Property(row => row.OwnerJobId).IsRequired(false);
        entity.Property(row => row.WorkflowId).IsRequired(false);
        entity.Property(row => row.ExpectedVersion).IsRequired(false).HasMaxLength(JobContract.VersionMaxLength);
        entity.Property(row => row.State).HasConversion<string>().HasMaxLength(32).IsRequired();
        entity.Property(row => row.PayloadVersion).IsRequired(false).HasMaxLength(JobContract.VersionMaxLength);
        entity.Property(row => row.PayloadDigest).IsRequired(false).HasMaxLength(64);
        entity.Property(row => row.PendingPayload).IsRequired(false);

        var receivedAt = entity.Property(row => row.ReceivedAt).IsRequired(false);
        var earlyReplyExpiresAt = entity.Property(row => row.EarlyReplyExpiresAt).IsRequired(false);
        var closedAt = entity.Property(row => row.ClosedAt).IsRequired(false);
        var workflowDeletedAt = entity.Property(row => row.WorkflowDeletedAt).IsRequired(false);
        var tombstoneExpiresAt = entity.Property(row => row.TombstoneExpiresAt).IsRequired(false);

        // EF Core SQLite cannot translate DateTimeOffset comparisons or ORDER BY; store comparable UTC ticks there.
        if (isSqlite)
        {
            receivedAt.HasConversion(_SqliteUtcTicksConverter);
            earlyReplyExpiresAt.HasConversion(_SqliteUtcTicksConverter);
            closedAt.HasConversion(_SqliteUtcTicksConverter);
            workflowDeletedAt.HasConversion(_SqliteUtcTicksConverter);
            tombstoneExpiresAt.HasConversion(_SqliteUtcTicksConverter);
        }

        if (contractCollation is not null)
        {
            entity.Property(row => row.ScopeKey).UseCollation(contractCollation);
            entity.Property(row => row.SignalName).UseCollation(contractCollation);
            entity.Property(row => row.Occurrence).UseCollation(contractCollation);
            entity.Property(row => row.TenantId).UseCollation(contractCollation);
            entity.Property(row => row.ExpectedVersion).UseCollation(contractCollation);
            entity.Property(row => row.PayloadVersion).UseCollation(contractCollation);
            entity.Property(row => row.PayloadDigest).UseCollation(contractCollation);
        }

        var ownerCol = JobsStorageNaming.QuotedColumn(style, nameof(JobSignalKeyEntity.OwnerJobId));
        var workflowCol = JobsStorageNaming.QuotedColumn(style, nameof(JobSignalKeyEntity.WorkflowId));
        var stateCol = JobsStorageNaming.QuotedColumn(style, nameof(JobSignalKeyEntity.State));
        var earlyExpCol = JobsStorageNaming.QuotedColumn(style, nameof(JobSignalKeyEntity.EarlyReplyExpiresAt));
        var tombExpCol = JobsStorageNaming.QuotedColumn(style, nameof(JobSignalKeyEntity.TombstoneExpiresAt));

        entity
            .HasIndex(row => new
            {
                row.ScopeKey,
                row.SignalName,
                row.Occurrence,
            })
            .IsUnique()
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Key"));

        entity
            .HasIndex(row => row.OwnerJobId)
            .HasFilter($"{ownerCol} IS NOT NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "OwnerJobId"));

        entity
            .HasIndex(row => row.WorkflowId)
            .HasFilter($"{workflowCol} IS NOT NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "WorkflowId"));

        // Supports the per-(ScopeKey, SignalName) unmatched early-reply cap CountAsync as an index-only range seek.
        entity
            .HasIndex(row => new
            {
                row.ScopeKey,
                row.SignalName,
                row.EarlyReplyExpiresAt,
            })
            .HasFilter($"{stateCol} = '{nameof(JobSignalKeyState.Unmatched)}' AND {ownerCol} IS NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Unmatched"));

        // Supports keyset-paged GetUnmatchedSignalRepliesAsync ordered by (ReceivedAt DESC, ScopeKey, SignalName, Occurrence).
        entity
            .HasIndex(row => new
            {
                row.ReceivedAt,
                row.ScopeKey,
                row.SignalName,
                row.Occurrence,
            })
            .HasFilter($"{stateCol} = '{nameof(JobSignalKeyState.Unmatched)}' AND {ownerCol} IS NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Unmatched_ReceivedAt"));

        // Supports the bounded sweep of expired unmatched early replies without scanning owned waits or tombstones.
        entity
            .HasIndex(row => row.EarlyReplyExpiresAt)
            .HasFilter(
                $"{stateCol} = '{nameof(JobSignalKeyState.Unmatched)}' AND {ownerCol} IS NULL AND {earlyExpCol} IS NOT NULL"
            )
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "EarlyReplyExpiresAt"));

        // Supports the bounded sweep of expired detached tombstones without touching keys owned by live waits.
        entity
            .HasIndex(row => row.TombstoneExpiresAt)
            .HasFilter($"{ownerCol} IS NULL AND {tombExpCol} IS NOT NULL")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "TombstoneExpiresAt"));

        entity.ToTable(table, schema);
        entity.ApplyJobsColumnNaming(style);

        // Per-(ScopeKey, SignalName) quota bucket table (804-byte clustered PK <= SQL Server 900-byte limit).
        var bucket = builder.Entity<JobSignalQuotaBucketEntity>();
        bucket.ExcludeFromAudit();

        var bucketTable = JobsStorageNaming.Table(style, JobsStorageNaming.JobSignalQuotaBuckets);
        bucket
            .HasKey(row => new { row.ScopeKey, row.SignalName })
            .HasName(HeadlessStorageNaming.PrimaryKeyName(style, bucketTable));

        bucket.Property(row => row.ScopeKey).IsRequired().HasMaxLength(2 + JobsTenancyOptions.TenantIdMaxLength);
        bucket.Property(row => row.SignalName).IsRequired().HasMaxLength(JobContract.NameMaxLength);
        bucket.Property(row => row.Revision).IsRequired();

        if (contractCollation is not null)
        {
            bucket.Property(row => row.ScopeKey).UseCollation(contractCollation);
            bucket.Property(row => row.SignalName).UseCollation(contractCollation);
        }

        bucket.ToTable(bucketTable, schema);
        bucket.ApplyJobsColumnNaming(style);
    }

    internal static void ValidateOrdinalScope(DbContext context)
    {
        var requiredCollation = JobsContractCollation.Require(
            context.Database.ProviderName,
            "Workflow signals require PostgreSQL, SQL Server, or the in-memory provider."
        );

        var model = context.GetService<IDesignTimeModel>().Model;
        var entity = model.FindEntityType(typeof(JobSignalKeyEntity));
        if (entity is null || entity.GetTableName() is null)
        {
            throw new InvalidOperationException(
                "Workflow signals require the signal-key mapping. Call modelBuilder.FinalizeJobsModel<TTimeJob>(this) "
                    + "at the end of OnModelCreating after all consumer mappings, then initialize the database from that model."
            );
        }

        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        foreach (
            var name in new[]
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
            var collation = entity.FindProperty(name)!.GetCollation(table) ?? model.GetCollation();
            if (!string.Equals(collation, requiredCollation, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Workflow signals require explicit collation '{requiredCollation}' for {nameof(JobSignalKeyEntity)}.{name}. "
                        + "Ensure JobSignalKeyConfigurations runs with contractCollation and initialize the database from that model."
                );
            }
        }
    }
}
