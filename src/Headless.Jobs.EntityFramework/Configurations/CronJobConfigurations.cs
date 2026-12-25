// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.EntityFramework;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Headless.Jobs;

/// <summary>EF Core mapping of the Jobs cron-definition table.</summary>
/// <param name="schema">The schema that holds the table.</param>
/// <param name="style">
/// The naming style of the database the model targets: <see cref="StorageNamingStyle.SnakeCase"/> on PostgreSQL and
/// <see cref="StorageNamingStyle.PascalCase"/> elsewhere. Pass <c>HeadlessStorageNaming.ForProvider(Database.ProviderName)</c>
/// so the model matches the names the Jobs runtime expects on that database.
/// </param>
/// <param name="contractCollation">The ordinal collation for the identity columns, or <see langword="null"/>.</param>
public sealed class CronJobConfigurations<TCronJob>(
    string schema,
    StorageNamingStyle style,
    string? contractCollation = null
) : IEntityTypeConfiguration<TCronJob>
    where TCronJob : CronJobEntity, new()
{
    public void Configure(EntityTypeBuilder<TCronJob> builder)
    {
        // Scheduler bookkeeping, not business data: an application context that audits by default would otherwise
        // write audit rows for every claim, heartbeat, and sweep.
        builder.ExcludeFromAudit();

        // SQL Server materializes datetime2 with DateTimeKind.Unspecified, so the watermark and projection need the
        // same normalization the occurrence timestamps use — their UTC contract must not depend on the host's Kind
        // defaults.
        var utcDateTimeConverter = new NormalizeDateTimeValueConverter();
        var nullableUtcDateTimeConverter = new NullableNormalizeDateTimeValueConverter();

        builder
            .Property(x => x.Function)
            .IsRequired()
            .HasMaxLength(JobContract.NameMaxLength)
            .HasConversion(value => JobContract.ValidateName(value), value => value);
        builder
            .Property(x => x.ContractVersion)
            .IsRequired()
            .HasMaxLength(JobContract.VersionMaxLength)
            .HasConversion(value => JobContract.ValidateVersion(value), value => value);
        if (contractCollation is not null)
        {
            builder.Property(x => x.Function).UseCollation(contractCollation);
            builder.Property(x => x.ContractVersion).UseCollation(contractCollation);
        }

        var table = JobsStorageNaming.Table(style, JobsStorageNaming.CronJobs);

        builder.HasKey("Id").HasName(HeadlessStorageNaming.PrimaryKeyName(style, table));

        builder.Property(e => e.Id).ValueGeneratedNever();

        builder.Property(e => e.IsPaused).HasDefaultValue(value: false);

        builder.Property(e => e.ScheduleRevision).HasDefaultValue(0L);

        builder.Property(e => e.TimeZoneId).HasMaxLength(128);
        // Occurrences copy the definition's correlation id into their own bounded column.
        builder.Property(e => e.CorrelationId).HasMaxLength(CausalScope.IdMaxLength);

        builder.Property(e => e.OnNodeDeath).HasConversion<string>().HasMaxLength(32);

        // The database default must be a valid enum name: migrated rows take the column default, and EF's
        // string conversion has no valid mapping for '' — an upgraded database would either fail materialization
        // on every cron read or leave '' rows that a SQL-side policy predicate can never match.
        builder
            .Property(e => e.OnMissedRun)
            .HasConversion<string>()
            .HasMaxLength(32)
            .HasDefaultValue(MissedRunPolicy.Coalesce);

        // Same valid-enum-name default rule as OnMissedRun.
        builder
            .Property(e => e.OnOverlap)
            .HasConversion<string>()
            .HasMaxLength(32)
            .HasDefaultValue(CronOverlapPolicy.Allow);

        builder.Property(e => e.EvaluationFingerprint).HasMaxLength(128);
        builder.Property(e => e.FingerprintFailureCount).HasDefaultValue(0);
        builder.Property(e => e.FingerprintRetryAfter).HasConversion(nullableUtcDateTimeConverter);

        builder.Property(e => e.ReconciledThrough).HasConversion(utcDateTimeConverter);

        builder.Property(e => e.NextDueAt).HasConversion(utcDateTimeConverter);

        // The scheduler selects due definitions by this column instead of evaluating every expression on every
        // node, so it carries the dispatch hot path and is indexed alongside the pause flag it is always filtered
        // with. The fingerprint sweep selects on staleness independently of due-ness, hence the second index.
        builder
            .HasIndex(nameof(CronJobEntity.IsPaused), nameof(CronJobEntity.NextDueAt))
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "IsPaused", "NextDueAt"));

        builder
            .HasIndex(nameof(CronJobEntity.EvaluationFingerprint))
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "EvaluationFingerprint"));
        builder
            .HasIndex(nameof(CronJobEntity.FingerprintRetryAfter), nameof(CronJobEntity.Id))
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "FingerprintRetryAfter", "Id"));

        // Cron is system-scope by contract (a tenant-scoped cron definition is rejected at schedule time), so
        // TenantId always persists null. Bound the column length for parity with time jobs; no tenant index — cron
        // pickup never filters by tenant.
        builder.Property(e => e.TenantId).IsRequired(false).HasMaxLength(JobsTenancyOptions.TenantIdMaxLength);
        builder.Property(e => e.Culture).IsRequired(false).HasMaxLength(JobContract.CultureMaxLength);
        builder.Property(e => e.UICulture).IsRequired(false).HasMaxLength(JobContract.CultureMaxLength);

        // Transient schedule-time authorization flag: never a column.
        builder.Ignore(e => e.IsSystemJob);

        builder.HasIndex("Expression").HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Expression"));

        // Index for common lookups by function + expression
        builder
            .HasIndex("Function", "Expression")
            .HasDatabaseName(HeadlessStorageNaming.IndexName(style, table, "Function", "Expression"));

        JobsChangeMarkerModelConfiguration.ConfigureColumn(builder, style, table);

        builder.ToTable(table, schema);
        builder.ApplyJobsColumnNaming(style);
    }
}
